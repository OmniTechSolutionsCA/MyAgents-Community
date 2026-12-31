using Microsoft.Data.Sqlite;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Security;
using MyAgents.Memory.Sqlite;
using MyAgents.Runtime.Chat;
using MyAgents.Runtime.Workers.Sqlite;
using MyAgents.Testing;

namespace MyAgents.Tests;

/// <summary>
/// Per-tenant quotas (<see cref="IAgentTenantQuotaProvider"/>: admission and lease limits on run backends, and default
/// execution budgets in the chat runtime), keyset paging of <see cref="IAgentRunControlPlane.ListRunsAsync"/>, and the
/// SQLite schema stamp (<c>myagents_schema</c>): in-place upgrade from version 1 and refusal of a newer database.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class QuotaPagingAndSchemaUnitTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-03T08:00:00Z");

    private static string TempPath(string name) =>
        Path.Combine(Path.GetTempPath(), $"myagents_{name}_{Guid.NewGuid():N}.db");

    private static void TryDelete(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
        {
            try
            {
                if (File.Exists(file))
                    File.Delete(file);
            }
            catch (IOException)
            {
                // SQLite may still hold the file; the OS temp folder is cleaned eventually.
            }
        }
    }

    /// <summary>A quota provider backed by a dictionary; unknown scopes have no quota.</summary>
    private sealed class QuotaTable(Dictionary<string, AgentTenantQuota> quotas) : IAgentTenantQuotaProvider
    {
        public List<string> Lookups { get; } = [];

        public ValueTask<AgentTenantQuota?> GetQuotaAsync(string scopeKey, CancellationToken cancellationToken = default)
        {
            Lookups.Add(scopeKey);
            return ValueTask.FromResult(quotas.TryGetValue(scopeKey, out var quota) ? quota : null);
        }
    }

    private static AgentRunRequest Run(string scope, string? key = null, string handler = "h") =>
        new(handler, "{}", IdempotencyKey: key, ScopeKey: scope);

    // ================================================================ Admission quota (MaxOutstandingRuns)

    [Test]
    public async Task OutstandingQuota_RejectsTheSubmissionOverTheLimit()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var quotas = new QuotaTable(new() { ["t1"] = new AgentTenantQuota(MaxOutstandingRuns: 2) });
        var backend = new InMemoryAgentRunBackend(null, new AgentRunBackendOptions { QuotaProvider = quotas });

        await backend.SubmitAsync(Run("t1"), ct);
        await backend.SubmitAsync(Run("t1"), ct);
        var rejected = await Assert.ThrowsAsync<AgentRunAdmissionRejectedException>(async () => await backend.SubmitAsync(Run("t1"), ct));

        Assert.Multiple(() =>
        {
            Assert.That(rejected!.ScopeKey, Is.EqualTo("t1"));
            Assert.That(rejected.Limit, Is.EqualTo(2));
            Assert.That(quotas.Lookups, Does.Contain("t1"));
        });
    }

    [Test]
    public async Task OutstandingQuota_OverridesTheBackendDefault_ForThatTenantOnly()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var quotas = new QuotaTable(new() { ["big"] = new AgentTenantQuota(MaxOutstandingRuns: 3) });
        var backend = new InMemoryAgentRunBackend(null, new AgentRunBackendOptions
        {
            MaxOutstandingRunsPerScope = 1,
            QuotaProvider = quotas,
        });

        for (var i = 0; i < 3; i++)
            await backend.SubmitAsync(Run("big"), ct);
        await backend.SubmitAsync(Run("small"), ct);

        await Assert.ThrowsAsync<AgentRunAdmissionRejectedException>(async () => await backend.SubmitAsync(Run("big"), ct));
        await Assert.ThrowsAsync<AgentRunAdmissionRejectedException>(async () => await backend.SubmitAsync(Run("small"), ct),
            "A tenant without a quota must fall back to the backend default of 1.");
    }

    [Test]
    public async Task OutstandingQuota_ATenantWithoutAQuotaAndNoDefault_IsUnlimited()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend(null, new AgentRunBackendOptions
        {
            QuotaProvider = new QuotaTable(new() { ["t1"] = new AgentTenantQuota(MaxOutstandingRuns: 1) }),
        });

        for (var i = 0; i < 25; i++)
            await backend.SubmitAsync(Run("other"), ct);

        Assert.Pass("25 runs were admitted for a tenant with no quota.");
    }

    [Test]
    public async Task OutstandingQuota_FinishedRunsFreeCapacity()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend(null, new AgentRunBackendOptions
        {
            QuotaProvider = new QuotaTable(new() { ["t1"] = new AgentTenantQuota(MaxOutstandingRuns: 1) }),
        });
        await backend.SubmitAsync(Run("t1"), ct);
        var lease = await backend.ClaimAsync("w", TimeSpan.FromMinutes(1), ct);
        await backend.CompleteAsync(lease!, "{}", ct);

        await Assert.DoesNotThrowAsync(async () => await backend.SubmitAsync(Run("t1"), ct));
    }

    [Test]
    public async Task OutstandingQuota_AResubmittedIdempotentRunIsDeduplicated_NotRejected()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend(null, new AgentRunBackendOptions
        {
            QuotaProvider = new QuotaTable(new() { ["t1"] = new AgentTenantQuota(MaxOutstandingRuns: 1) }),
        });
        var first = await backend.SubmitAsync(Run("t1", key: "k1"), ct);

        var again = await backend.SubmitAsync(Run("t1", key: "k1"), ct);

        Assert.That(again.WasDeduplicated, Is.True);
        Assert.That(again.RunId, Is.EqualTo(first.RunId));
    }

    [Test]
    public async Task OutstandingQuota_IsEnforcedBySqliteToo()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("quota");
        try
        {
            var backend = new SqliteAgentRunBackend(path, null, new AgentRunBackendOptions
            {
                QuotaProvider = new QuotaTable(new() { ["t1"] = new AgentTenantQuota(MaxOutstandingRuns: 1) }),
            });
            await backend.SubmitAsync(Run("t1"), ct);

            var rejected = await Assert.ThrowsAsync<AgentRunAdmissionRejectedException>(async () => await backend.SubmitAsync(Run("t1"), ct));
            Assert.That(rejected!.Limit, Is.EqualTo(1));
        }
        finally
        {
            TryDelete(path);
        }
    }

    // ================================================================ Lease quota (MaxLeasedRuns)

    [Test]
    public async Task LeaseQuota_LimitsHowManyOfATenantsRunsAreLeasedAtOnce()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend(null, new AgentRunBackendOptions
        {
            QuotaProvider = new QuotaTable(new() { ["t1"] = new AgentTenantQuota(MaxLeasedRuns: 1) }),
        });
        await backend.SubmitAsync(Run("t1"), ct);
        await backend.SubmitAsync(Run("t1"), ct);

        var first = await backend.ClaimAsync("w1", TimeSpan.FromMinutes(1), ct);
        var second = await backend.ClaimAsync("w2", TimeSpan.FromMinutes(1), ct);

        Assert.That(first, Is.Not.Null);
        Assert.That(second, Is.Null, "A second run of the same tenant was leased over its quota.");

        await backend.CompleteAsync(first!, "{}", ct);
        Assert.That(await backend.ClaimAsync("w2", TimeSpan.FromMinutes(1), ct), Is.Not.Null,
            "The next run must be claimable once the leased one finishes.");
    }

    [Test]
    public async Task LeaseQuota_DoesNotBlockOtherTenants()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend(new ManualClock(Start), new AgentRunBackendOptions
        {
            QuotaProvider = new QuotaTable(new() { ["t1"] = new AgentTenantQuota(MaxLeasedRuns: 1) }),
        });
        await backend.SubmitAsync(Run("t1"), ct);
        await backend.SubmitAsync(Run("t1"), ct);
        await backend.SubmitAsync(Run("t2"), ct);

        var leased = new List<string?>();
        while (await backend.ClaimAsync("w", TimeSpan.FromMinutes(1), ct) is { } lease)
            leased.Add(lease.Request.ScopeKey);

        Assert.That(leased, Is.EquivalentTo(new[] { "t1", "t2" }));
    }

    // ================================================================ Quota validation

    [Test]
    public void Quota_Validation_RejectsNonPositiveLimitsAndBadBudgets()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(new AgentTenantQuota(MaxOutstandingRuns: 0).Validate);
            Assert.Throws<ArgumentOutOfRangeException>(new AgentTenantQuota(MaxLeasedRuns: 0).Validate);
            Assert.Throws<ArgumentOutOfRangeException>(new AgentTenantQuota(DefaultBudget: new ExecutionBudget(MaxToolCalls: 0)).Validate);
            Assert.Throws<ArgumentOutOfRangeException>(new ExecutionBudget(MaxTotalTokens: -1).Validate);
            Assert.Throws<ArgumentOutOfRangeException>(new ExecutionBudget(MaxDuration: TimeSpan.Zero).Validate);
            Assert.Throws<ArgumentOutOfRangeException>(new AgentRunBackendOptions { MaxOutstandingRunsPerScope = 0 }.Validate);
            Assert.Throws<ArgumentOutOfRangeException>(new AgentRunBackendOptions { MaxLeasedRunsPerScope = 0 }.Validate);
            Assert.DoesNotThrow(new AgentTenantQuota(1, 1, new ExecutionBudget(1, 1, TimeSpan.FromTicks(1))).Validate);
            Assert.DoesNotThrow(new AgentTenantQuota().Validate);
        });
    }

    // ================================================================ Tenant default budget in the chat runtime

    /// <summary>Runs one turn in which the model calls a tool <paramref name="toolCalls"/> times, under a tenant.</summary>
    private static async Task<ScriptedTool> RunTurnWithToolCalls(
        int toolCalls,
        ChatClientRuntimeOptions options,
        string? tenant,
        CancellationToken ct)
    {
        var tool = ScriptedTool.Returning("lookup", "ok");
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer(
            "lookup", toolCalls, "done", i => new Dictionary<string, object?> { ["name"] = $"q{i}" }));
        var accessor = new AsyncLocalAgentTenantContextAccessor();
        options.TenantContextAccessor = accessor;
        options.MaxToolRoundTrips = 10;
        var session = ToolPolicyKit.Session(model, options, [new ToolsFeature(tool)]);

        using (accessor.BeginScope(tenant is null ? null : new AgentTenantContext(tenant)))
            await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);
        return tool;
    }

    [Test]
    public async Task TenantBudget_StopsATurnThatMakesMoreToolCallsThanTheTenantAllows()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var options = new ChatClientRuntimeOptions
        {
            TenantQuotaProvider = new QuotaTable(new() { ["t1"] = new AgentTenantQuota(DefaultBudget: new ExecutionBudget(MaxToolCalls: 1)) }),
        };

        var thrown = await Assert.CatchAsync(async () => await RunTurnWithToolCalls(2, options, "t1", ct));

        var budget = ToolPolicyKit.FindInChain<ExecutionBudgetExceededException>(thrown);
        Assert.That(budget, Is.Not.Null, $"Expected a budget error, got: {thrown}");
        Assert.Multiple(() =>
        {
            Assert.That(budget!.Kind, Is.EqualTo(ExecutionBudgetKind.ToolCalls));
            Assert.That(budget.Limit, Is.EqualTo(1));
            Assert.That(budget.Observed, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task TenantBudget_ATurnWithinTheBudget_Completes()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var options = new ChatClientRuntimeOptions
        {
            TenantQuotaProvider = new QuotaTable(new() { ["t1"] = new AgentTenantQuota(DefaultBudget: new ExecutionBudget(MaxToolCalls: 2)) }),
        };

        var tool = await RunTurnWithToolCalls(2, options, "t1", ct);

        Assert.That(tool.Calls, Is.EqualTo(2), "Exactly at the budget must be allowed.");
    }

    [Test]
    public async Task TenantBudget_WinsOverTheRuntimeDefault()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var options = new ChatClientRuntimeOptions
        {
            DefaultExecutionBudget = new ExecutionBudget(MaxToolCalls: 1),
            TenantQuotaProvider = new QuotaTable(new() { ["t1"] = new AgentTenantQuota(DefaultBudget: new ExecutionBudget(MaxToolCalls: 5)) }),
        };

        var tool = await RunTurnWithToolCalls(3, options, "t1", ct);

        Assert.That(tool.Calls, Is.EqualTo(3));
    }

    [Test]
    public async Task TenantWithoutABudget_FallsBackToTheRuntimeDefault()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var options = new ChatClientRuntimeOptions
        {
            DefaultExecutionBudget = new ExecutionBudget(MaxToolCalls: 1),
            TenantQuotaProvider = new QuotaTable(new() { ["t1"] = new AgentTenantQuota(MaxOutstandingRuns: 5) }),
        };

        var thrown = await Assert.CatchAsync(async () => await RunTurnWithToolCalls(2, options, "t1", ct));

        Assert.That(ToolPolicyKit.FindInChain<ExecutionBudgetExceededException>(thrown), Is.Not.Null, $"Got: {thrown}");
    }

    [Test]
    public async Task NoActiveTenant_TheQuotaProviderIsNotConsulted()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var quotas = new QuotaTable(new() { ["t1"] = new AgentTenantQuota(DefaultBudget: new ExecutionBudget(MaxToolCalls: 1)) });
        var options = new ChatClientRuntimeOptions { TenantQuotaProvider = quotas };

        var tool = await RunTurnWithToolCalls(3, options, tenant: null, ct);

        Assert.That(tool.Calls, Is.EqualTo(3));
        Assert.That(quotas.Lookups, Is.Empty);
    }

    // ================================================================ Keyset paging

    private static IEnumerable<TestCaseData> Backends()
    {
        yield return new TestCaseData("memory").SetName("{m}(InMemory)");
        yield return new TestCaseData("sqlite").SetName("{m}(Sqlite)");
    }

    /// <summary>A control plane over a backend whose clock never moves, so every run has the same creation time.</summary>
    private static (IAgentRunBackend Backend, IAgentRunControlPlane Plane, string? Path) FrozenBackend(string kind)
    {
        var clock = new ManualClock(Start);
        if (kind == "memory")
        {
            var memory = new InMemoryAgentRunBackend(clock);
            return (memory, memory, null);
        }

        var path = TempPath("paging");
        var sqlite = new SqliteAgentRunBackend(path, clock);
        return (sqlite, sqlite, path);
    }

    private static async Task<List<List<AgentRunRecord>>> PageThrough(
        IAgentRunControlPlane plane, AgentRunQuery first, CancellationToken ct)
    {
        var pages = new List<List<AgentRunRecord>>();
        var query = first;
        while (true)
        {
            var page = (await plane.ListRunsAsync(query, ct)).ToList();
            if (page.Count == 0)
                break;
            pages.Add(page);
            var last = page[^1];
            query = query with { CreatedBefore = last.CreatedAt, CreatedBeforeRunId = last.RunId };
            Assert.That(pages, Has.Count.LessThan(50), "Paging did not terminate.");
        }

        return pages;
    }

    [TestCaseSource(nameof(Backends))]
    public async Task Paging_RunsCreatedInTheSameInstant_AreEachReturnedExactlyOnce(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var (backend, plane, path) = FrozenBackend(kind);
        try
        {
            var ids = new List<string>();
            for (var i = 0; i < 7; i++)
                ids.Add((await backend.SubmitAsync(Run("t1"), ct)).RunId);

            var pages = await PageThrough(plane, new AgentRunQuery(Limit: 3), ct);

            var seen = pages.SelectMany(p => p).Select(r => r.RunId).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(pages.Select(p => p.Count), Is.EqualTo(new[] { 3, 3, 1 }));
                Assert.That(seen, Is.Unique, "A run appeared on two pages.");
                Assert.That(seen, Is.EquivalentTo(ids), "A run was skipped.");
                Assert.That(seen, Is.Ordered.Descending.Using<string>(StringComparer.Ordinal),
                    "Runs created in the same instant are ordered by run id, newest page first.");
            });
        }
        finally
        {
            if (path is not null)
                TryDelete(path);
        }
    }

    [TestCaseSource(nameof(Backends))]
    public async Task Paging_IsNewestFirst_AndRunsAddedAfterTheFirstPageDoNotShiftLaterPages(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var clock = new ManualClock(Start);
        IAgentRunBackend backend;
        string? path = null;
        if (kind == "memory")
        {
            backend = new InMemoryAgentRunBackend(clock);
        }
        else
        {
            path = TempPath("paging-order");
            backend = new SqliteAgentRunBackend(path, clock);
        }

        try
        {
            var plane = (IAgentRunControlPlane)backend;
            var older = new List<string>();
            for (var i = 0; i < 4; i++)
            {
                older.Add((await backend.SubmitAsync(Run("t1"), ct)).RunId);
                clock.Advance(TimeSpan.FromSeconds(1));
            }

            var page1 = await plane.ListRunsAsync(new AgentRunQuery(Limit: 2), ct);
            var newer = (await backend.SubmitAsync(Run("t1"), ct)).RunId;
            var page2 = await plane.ListRunsAsync(
                new AgentRunQuery(Limit: 2, CreatedBefore: page1[^1].CreatedAt, CreatedBeforeRunId: page1[^1].RunId), ct);

            Assert.Multiple(() =>
            {
                Assert.That(page1.Select(r => r.RunId), Is.EqualTo(new[] { older[3], older[2] }));
                Assert.That(page2.Select(r => r.RunId), Is.EqualTo(new[] { older[1], older[0] }));
                Assert.That(page2.Select(r => r.RunId), Does.Not.Contain(newer));
            });
        }
        finally
        {
            if (path is not null)
                TryDelete(path);
        }
    }

    [TestCaseSource(nameof(Backends))]
    public async Task Paging_KeepsFiltersAcrossPages(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var (backend, plane, path) = FrozenBackend(kind);
        try
        {
            for (var i = 0; i < 5; i++)
            {
                await backend.SubmitAsync(Run("t1", handler: "keep"), ct);
                await backend.SubmitAsync(Run("t1", handler: "drop"), ct);
                await backend.SubmitAsync(Run("t2", handler: "keep"), ct);
            }

            var pages = await PageThrough(plane, new AgentRunQuery(ScopeKey: "t1", HandlerId: "keep", Limit: 2), ct);

            var all = pages.SelectMany(p => p).ToList();
            Assert.That(all, Has.Count.EqualTo(5));
            Assert.That(all.All(r => r.Request.ScopeKey == "t1" && r.Request.HandlerId == "keep"), Is.True);
        }
        finally
        {
            if (path is not null)
                TryDelete(path);
        }
    }

    [Test]
    public async Task Paging_AnEmptyBackend_ReturnsAnEmptyFirstPage()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        Assert.That(await new InMemoryAgentRunBackend().ListRunsAsync(new AgentRunQuery(), ct), Is.Empty);
    }

    [Test]
    public void Paging_QueryValidation()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(new AgentRunQuery(Limit: 0).Validate);
            Assert.Throws<ArgumentOutOfRangeException>(new AgentRunQuery(Limit: AgentRunQuery.MaxLimit + 1).Validate);
            Assert.Throws<ArgumentException>(new AgentRunQuery(CreatedBeforeRunId: "x").Validate,
                "A run-id cursor without a time cursor must be rejected.");
            Assert.DoesNotThrow(new AgentRunQuery(Limit: AgentRunQuery.MaxLimit).Validate);
            Assert.DoesNotThrow(new AgentRunQuery(Limit: 1, CreatedBefore: Start).Validate);
        });
    }

    [Test]
    public async Task Paging_TheBackendRejectsAnInvalidQuery()
    {
        await Assert.CatchAsync<ArgumentException>(async () =>
            await new InMemoryAgentRunBackend().ListRunsAsync(new AgentRunQuery(Limit: 0)));
    }

    // ================================================================ Schema stamp

    private static int? StampedVersion(string path, string component)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT version FROM myagents_schema WHERE component = $c";
        command.Parameters.AddWithValue("$c", component);
        return command.ExecuteScalar() is long v ? (int)v : null;
    }

    private static void Exec(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string? IndexSql(string path, string index)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'index' AND name = $n";
        command.Parameters.AddWithValue("$n", index);
        return command.ExecuteScalar() as string;
    }

    /// <summary>Opens each SQLite store on <paramref name="path"/> and forces it to touch its schema.</summary>
    private static async Task OpenAsync(string component, string path, CancellationToken ct)
    {
        switch (component)
        {
            case "runs":
                await new SqliteAgentRunBackend(path).GetAsync("none", ct);
                break;
            case "schedules":
                await new SqliteAgentScheduleStore(path).ListAsync(ct);
                break;
            case "approvals":
                using (new SqliteSessionApprovalMemory($"Data Source={path}"))
                {
                }

                break;
            case "memory":
                using (var store = new SqliteMemoryStore(path))
                    await store.GetAsync("ns", "key", ct);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(component));
        }
    }

    [TestCase("runs", 2)]
    [TestCase("schedules", 1)]
    [TestCase("approvals", 1)]
    [TestCase("memory", 1)]
    public async Task Schema_AFreshDatabaseIsStampedWithTheCurrentVersion(string component, int version)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath($"schema-fresh-{component}");
        try
        {
            await OpenAsync(component, path, ct);

            Assert.That(StampedVersion(path, component), Is.EqualTo(version));
        }
        finally
        {
            TryDelete(path);
        }
    }

    [TestCase("runs", 2)]
    [TestCase("schedules", 1)]
    [TestCase("approvals", 1)]
    [TestCase("memory", 1)]
    public async Task Schema_ADatabaseStampedByANewerBuild_IsRefused_AndLeftUntouched(string component, int current)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath($"schema-newer-{component}");
        try
        {
            await OpenAsync(component, path, ct);
            Exec(path, $"UPDATE myagents_schema SET version = 99 WHERE component = '{component}'");

            var thrown = await Assert.CatchAsync(async () => await OpenAsync(component, path, ct));

            var mismatch = ToolPolicyKit.FindInChain<SchemaVersionMismatchException>(thrown);
            Assert.That(mismatch, Is.Not.Null, $"Expected a schema mismatch, got: {thrown}");
            Assert.Multiple(() =>
            {
                Assert.That(mismatch!.Component, Is.EqualTo(component));
                Assert.That(mismatch.DatabaseVersion, Is.EqualTo(99));
                Assert.That(mismatch.CurrentVersion, Is.EqualTo(current));
                Assert.That(StampedVersion(path, component), Is.EqualTo(99), "The refused database was rewritten.");
            });
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Test]
    public async Task Schema_ReopeningACurrentDatabase_KeepsItsDataAndVersion()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("schema-reopen");
        try
        {
            var runId = (await new SqliteAgentRunBackend(path).SubmitAsync(Run("t1"), ct)).RunId;

            var reopened = new SqliteAgentRunBackend(path);

            Assert.That(await reopened.GetAsync(runId, ct), Is.Not.Null);
            Assert.That(StampedVersion(path, "runs"), Is.EqualTo(2));
        }
        finally
        {
            TryDelete(path);
        }
    }

    /// <summary>
    /// Rewinds a current run database to its version-1 shape: the version-2 indexes are removed and the waiting-deadline
    /// index is put back with its version-1 filter. With <paramref name="stamp"/> null the stamp row is deleted too,
    /// as in a database written before stamping existed.
    /// </summary>
    private static void RewindRunsToVersion1(string path, int? stamp)
    {
        Exec(path, """
            DROP INDEX IF EXISTS ix_agent_runs_scope_created;
            DROP INDEX IF EXISTS ix_agent_runs_created;
            DROP INDEX IF EXISTS ix_agent_runs_waiting_deadline;
            CREATE INDEX ix_agent_runs_waiting_deadline ON agent_runs(deadline_ticks)
                WHERE status = 3 AND deadline_ticks IS NOT NULL;
            """);
        Exec(path, stamp is null
            ? "DELETE FROM myagents_schema WHERE component = 'runs'"
            : $"UPDATE myagents_schema SET version = {stamp} WHERE component = 'runs'");
    }

    [TestCase(null, TestName = "Schema_AnUnstampedVersion1RunDatabase_IsUpgradedInPlace")]
    [TestCase(1, TestName = "Schema_AStampedVersion1RunDatabase_IsUpgradedInPlace")]
    public async Task Schema_Version1RunDatabase_IsUpgradedInPlace(int? stamp)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("schema-upgrade");
        try
        {
            var runId = (await new SqliteAgentRunBackend(path).SubmitAsync(Run("t1"), ct)).RunId;
            RewindRunsToVersion1(path, stamp);
            Assert.That(IndexSql(path, "ix_agent_runs_created"), Is.Null, "The rewind did not remove the version-2 index.");

            var upgraded = new SqliteAgentRunBackend(path);
            var run = await upgraded.GetAsync(runId, ct);

            Assert.Multiple(() =>
            {
                Assert.That(run, Is.Not.Null, "The run written before the upgrade is gone.");
                Assert.That(StampedVersion(path, "runs"), Is.EqualTo(2));
                Assert.That(IndexSql(path, "ix_agent_runs_created"), Is.Not.Null);
                Assert.That(IndexSql(path, "ix_agent_runs_scope_created"), Is.Not.Null);
                Assert.That(IndexSql(path, "ix_agent_runs_waiting_deadline"), Does.Contain("status = 2"),
                    "The version-2 fix to the waiting-deadline index was not applied.");
            });
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Test]
    public async Task Schema_ComponentsAreStampedIndependently_InOneDatabase()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("schema-shared");
        try
        {
            await OpenAsync("runs", path, ct);
            await OpenAsync("schedules", path, ct);
            Exec(path, "UPDATE myagents_schema SET version = 99 WHERE component = 'schedules'");

            await Assert.DoesNotThrowAsync(async () => await OpenAsync("runs", path, ct),
                "A newer stamp on another component must not block this one.");
            await Assert.CatchAsync(async () => await OpenAsync("schedules", path, ct));
        }
        finally
        {
            TryDelete(path);
        }
    }
}
