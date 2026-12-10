using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers.Postgres;
using MyAgents.Runtime.Workers.Sqlite;
using MyAgents.Testing;
using Npgsql;
using NUnit.Framework;
using Testcontainers.PostgreSql;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0010 §6.8 (R12): <see cref="AgentRunRequest.IdempotencyKey"/> deduplicates within
/// <see cref="AgentRunRequest.ScopeKey"/> only. A key one tenant used must never make another tenant's submission
/// resolve to the first tenant's run.
/// </summary>
[TestFixture]
public sealed class IdempotencyScopeTests
{
    private const string Key = "order-42";

    public enum BackendKind
    {
        InMemory,
        Sqlite
    }

    private static IEnumerable<TestCaseData> Cases()
    {
        foreach (var kind in new[] { BackendKind.InMemory, BackendKind.Sqlite })
        {
            yield return new TestCaseData(kind, false).SetName($"{kind}_unlimited");
            yield return new TestCaseData(kind, true).SetName($"{kind}_with_outstanding_limit");
        }
    }

    [TestCaseSource(nameof(Cases))]
    public Task Idempotency_keys_are_scoped_per_tenant(BackendKind kind, bool withOutstandingLimit) =>
        WithBackendAsync(kind, withOutstandingLimit, AssertScopedIdempotencyAsync);

    /// <summary>RFC 0010 §6.10 (R14): reusing a key in a scope for a different request is a conflict, not a dedup.</summary>
    [TestCaseSource(nameof(Cases))]
    public Task Reusing_a_key_for_a_different_request_is_a_conflict(BackendKind kind, bool withOutstandingLimit) =>
        WithBackendAsync(kind, withOutstandingLimit, AssertConflictsAsync);

    public static IEnumerable<TestCaseData> SameRequestCases()
    {
        var baseline = new AgentRunRequest("h", "{\"a\":1}", IdempotencyKey: "k", ScopeKey: "s", BatchId: "b", CaseId: "c");
        yield return new TestCaseData(baseline, baseline with { }, true).SetName("Identical");
        yield return new TestCaseData(baseline, baseline with { Deadline = DateTimeOffset.UnixEpoch }, true).SetName("DeadlineIgnored");
        yield return new TestCaseData(baseline, baseline with { MaxAttempts = 9 }, true).SetName("MaxAttemptsIgnored");
        yield return new TestCaseData(baseline, baseline with { HandlerId = "other" }, false).SetName("HandlerIdDiffers");
        yield return new TestCaseData(baseline, baseline with { InputJson = "{\"a\":2}" }, false).SetName("InputJsonDiffers");
        yield return new TestCaseData(baseline, baseline with { InputJson = "{ \"a\":1}" }, false).SetName("InputJsonComparedAsExactText");
        yield return new TestCaseData(baseline, baseline with { ScopeKey = "other" }, false).SetName("ScopeKeyDiffers");
        yield return new TestCaseData(baseline, baseline with { BatchId = null }, false).SetName("BatchIdDiffers");
        yield return new TestCaseData(baseline, baseline with { CaseId = "other" }, false).SetName("CaseIdDiffers");
    }

    [TestCaseSource(nameof(SameRequestCases))]
    public void IsSameRequest_compares_handler_input_scope_batch_and_case(AgentRunRequest existing, AgentRunRequest requested, bool expected) =>
        Assert.That(AgentRunIdempotency.IsSameRequest(existing, requested), Is.EqualTo(expected));

    [Test]
    public void Conflict_exception_is_an_InvalidOperationException_with_the_conflicting_identity()
    {
        var ex = new AgentRunIdempotencyConflictException("s", "k", "run-1");
        Assert.Multiple(() =>
        {
            Assert.That(ex, Is.InstanceOf<InvalidOperationException>(), "callers that caught InvalidOperationException keep working");
            Assert.That(ex.ScopeKey, Is.EqualTo("s"));
            Assert.That(ex.IdempotencyKey, Is.EqualTo("k"));
            Assert.That(ex.ExistingRunId, Is.EqualTo("run-1"));
            Assert.That(ex.Message, Does.Contain("already associated with a different run request"));
        });
    }

    private static async Task WithBackendAsync(BackendKind kind, bool withOutstandingLimit, Func<IAgentRunBackend, Task> assert)
    {
        var options = Options(withOutstandingLimit);
        string? path = null;
        IAgentRunBackend backend;
        if (kind == BackendKind.InMemory)
        {
            backend = new InMemoryAgentRunBackend(timeProvider: null, options);
        }
        else
        {
            path = Path.Combine(Path.GetTempPath(), $"myagents-idem-{Guid.NewGuid():N}.db");
            backend = new SqliteAgentRunBackend(path, timeProvider: null, options);
        }

        try
        {
            await assert(backend);
        }
        finally
        {
            if (path is not null)
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                try { File.Delete(path); } catch (IOException) { /* best-effort cleanup */ }
            }
        }
    }

    [Test]
    [Category("Docker")]
    public async Task Postgres_idempotency_keys_are_scoped_per_tenant_and_legacy_global_index_is_migrated()
    {
        PostgreSqlContainer container;
        try
        {
            container = new PostgreSqlBuilder("postgres:16-alpine").Build();
            await container.StartAsync();
        }
        catch (Exception ex)
        {
            Assert.Ignore($"Docker is not available for Testcontainers: {ex.Message}");
            return;
        }

        await using (container)
        {
            await using var dataSource = NpgsqlDataSource.Create(container.GetConnectionString());
            var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
            var typeInfo = (JsonTypeInfo<AgentRunRecord>)jsonOptions.GetTypeInfo(typeof(AgentRunRecord));

            // Reproduce a database created by 1.6.0: global UNIQUE(idempotency_key), holding tenant A's key.
            await using (var legacy = new PostgresAgentRunBackend(dataSource, typeInfo))
                await legacy.EnsureSchemaAsync();
            await ExecuteAsync(dataSource, """
                DROP INDEX IF EXISTS ux_agent_runs_scope_idempotency;
                CREATE UNIQUE INDEX IF NOT EXISTS ix_agent_runs_idempotency
                    ON agent_runs(idempotency_key) WHERE idempotency_key IS NOT NULL;
                DROP TABLE IF EXISTS myagents_schema;
                """);
            var legacyRecord = new AgentRunRecord(
                "legacy-run",
                new AgentRunRequest("h", "{}", IdempotencyKey: "legacy-key", ScopeKey: "legacy-tenant"),
                AgentRunStatus.Cancelled,
                Attempt: 0,
                FailureCount: 0,
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow);
            await using (var insert = dataSource.CreateCommand("""
                INSERT INTO agent_runs (run_id, scope_key, idempotency_key, status, created_at, record_json)
                VALUES ('legacy-run', 'legacy-tenant', 'legacy-key', 6, now(), $1::jsonb);
                """))
            {
                insert.Parameters.AddWithValue(JsonSerializer.Serialize(legacyRecord, typeInfo));
                await insert.ExecuteNonQueryAsync();
            }

            // Upgrading must succeed against existing data and replace the global index.
            await using (var upgraded = new PostgresAgentRunBackend(dataSource, typeInfo))
            {
                await upgraded.EnsureSchemaAsync();
                await upgraded.EnsureSchemaAsync(); // idempotent
            }

            var indexes = await QueryStringsAsync(dataSource, "SELECT indexname FROM pg_indexes WHERE tablename = 'agent_runs';");
            Assert.That(indexes, Does.Not.Contain("ix_agent_runs_idempotency"), "the global unique index must be dropped");
            Assert.That(indexes, Does.Contain("ux_agent_runs_scope_idempotency"));

            // The dedup lookup must be an index probe, not a scan of every tenant's runs.
            await using (var connection = await dataSource.OpenConnectionAsync())
            {
                await using (var off = new NpgsqlCommand("SET enable_seqscan = off;", connection))
                    await off.ExecuteNonQueryAsync();
                await using var explain = new NpgsqlCommand("EXPLAIN " + PostgresAgentRunBackend.FindByIdempotencyKeySql, connection);
                explain.Parameters.Add(new NpgsqlParameter<string> { TypedValue = "tenant-a" });
                explain.Parameters.Add(new NpgsqlParameter<string> { TypedValue = Key });
                var plan = new List<string>();
                await using (var reader = await explain.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                        plan.Add(reader.GetString(0));
                }

                Assert.That(string.Join('\n', plan), Does.Contain("ux_agent_runs_scope_idempotency").And.Not.Contain("Seq Scan"));
            }

            foreach (var withOutstandingLimit in new[] { false, true })
            {
                await ExecuteAsync(dataSource, "DELETE FROM agent_runs WHERE run_id <> 'legacy-run';");
                await using var backend = new PostgresAgentRunBackend(dataSource, typeInfo, options: Options(withOutstandingLimit));

                await AssertScopedIdempotencyAsync(backend);
                await AssertConflictsAsync(backend);

                // The legacy row still deduplicates within its own scope, and no longer blocks other scopes.
                var legacySame = await backend.SubmitAsync(new AgentRunRequest("h", "{}", IdempotencyKey: "legacy-key", ScopeKey: "legacy-tenant"));
                var legacyOther = await backend.SubmitAsync(new AgentRunRequest("h", "{}", IdempotencyKey: "legacy-key", ScopeKey: "tenant-a"));
                Assert.Multiple(() =>
                {
                    Assert.That(legacySame, Is.EqualTo(new AgentRunSubmission("legacy-run", WasDeduplicated: true)));
                    Assert.That(legacyOther.RunId, Is.Not.EqualTo("legacy-run"));
                    Assert.That(legacyOther.WasDeduplicated, Is.False);
                });

                // Concurrent submissions of one key resolve to exactly one run per scope.
                var racing = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => backend.SubmitAsync(
                    new AgentRunRequest("h", "{}", IdempotencyKey: "race", ScopeKey: i % 2 == 0 ? "tenant-a" : "tenant-b")).AsTask()));
                var perScope = racing.Select((s, i) => (Scope: i % 2 == 0 ? "tenant-a" : "tenant-b", s.RunId))
                    .GroupBy(x => x.Scope)
                    .ToDictionary(g => g.Key, g => g.Select(x => x.RunId).Distinct().Count());
                Assert.Multiple(() =>
                {
                    Assert.That(perScope["tenant-a"], Is.EqualTo(1));
                    Assert.That(perScope["tenant-b"], Is.EqualTo(1));
                    Assert.That(racing.Count(s => !s.WasDeduplicated), Is.EqualTo(2));
                });
            }
        }
    }

    private static AgentRunBackendOptions Options(bool withOutstandingLimit) =>
        withOutstandingLimit ? new AgentRunBackendOptions { MaxOutstandingRunsPerScope = 100 } : new AgentRunBackendOptions();

    private static async Task AssertScopedIdempotencyAsync(IAgentRunBackend backend)
    {
        var a1 = await backend.SubmitAsync(new AgentRunRequest("h", "{}", IdempotencyKey: Key, ScopeKey: "tenant-a"));
        var b1 = await backend.SubmitAsync(new AgentRunRequest("h", "{}", IdempotencyKey: Key, ScopeKey: "tenant-b"));
        var unscoped = await backend.SubmitAsync(new AgentRunRequest("h", "{}", IdempotencyKey: Key));
        var a2 = await backend.SubmitAsync(new AgentRunRequest("h", "{}", IdempotencyKey: Key, ScopeKey: "tenant-a"));
        var b2 = await backend.SubmitAsync(new AgentRunRequest("h", "{}", IdempotencyKey: Key, ScopeKey: "tenant-b"));
        var unscoped2 = await backend.SubmitAsync(new AgentRunRequest("h", "{}", IdempotencyKey: Key));

        Assert.Multiple(() =>
        {
            Assert.That(new[] { a1.WasDeduplicated, b1.WasDeduplicated, unscoped.WasDeduplicated }, Is.All.False,
                "a key used by another scope must not deduplicate");
            Assert.That(new[] { a1.RunId, b1.RunId, unscoped.RunId }, Is.Unique);
            Assert.That(a2, Is.EqualTo(new AgentRunSubmission(a1.RunId, WasDeduplicated: true)));
            Assert.That(b2, Is.EqualTo(new AgentRunSubmission(b1.RunId, WasDeduplicated: true)));
            Assert.That(unscoped2, Is.EqualTo(new AgentRunSubmission(unscoped.RunId, WasDeduplicated: true)));
        });

        var recordB = await backend.GetAsync(b1.RunId);
        Assert.That(recordB?.Request.ScopeKey, Is.EqualTo("tenant-b"), "tenant B's run must be its own");
    }

    private static async Task AssertConflictsAsync(IAgentRunBackend backend)
    {
        var original = new AgentRunRequest("h", "{\"n\":1}", IdempotencyKey: "conflict-key", ScopeKey: "tenant-c", BatchId: "b", CaseId: "c");
        var first = await backend.SubmitAsync(original);

        foreach (var different in new[]
                 {
                     original with { HandlerId = "other" },
                     original with { InputJson = "{\"n\":2}" },
                     original with { BatchId = "other" },
                     original with { CaseId = null },
                 })
        {
            var ex = Assert.ThrowsAsync<AgentRunIdempotencyConflictException>(async () => await backend.SubmitAsync(different));
            Assert.Multiple(() =>
            {
                Assert.That(ex!.ScopeKey, Is.EqualTo("tenant-c"));
                Assert.That(ex.IdempotencyKey, Is.EqualTo("conflict-key"));
                Assert.That(ex.ExistingRunId, Is.EqualTo(first.RunId));
            });
        }

        // Fields outside the comparison (scheduling knobs) still deduplicate.
        var retuned = await backend.SubmitAsync(original with { MaxAttempts = 7, Deadline = DateTimeOffset.UtcNow.AddDays(1) });
        Assert.That(retuned, Is.EqualTo(new AgentRunSubmission(first.RunId, WasDeduplicated: true)));

        // The same request in another scope is unrelated.
        var otherScope = await backend.SubmitAsync(original with { ScopeKey = "tenant-d", InputJson = "{\"n\":2}" });
        Assert.That(otherScope.WasDeduplicated, Is.False);
    }

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> QueryStringsAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
            values.Add(reader.GetString(0));
        return values;
    }
}
