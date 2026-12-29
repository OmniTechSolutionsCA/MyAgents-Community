using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers.Postgres;
using MyAgents.Runtime.Workers.Sqlite;
using MyAgents.Testing;
using NUnit.Framework;
using Testcontainers.PostgreSql;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0010 §6.1 (R5): replay is idempotent, the batch applies the replayable-status filter before the limit, never
/// loses partial results to admission rejection, is bounded, resumable via <see cref="AgentRunReplayBatchResult.NextPage"/>,
/// and submits straight from listed records (no per-run reads).
/// </summary>
[TestFixture]
public sealed class AgentRunReplayTests
{
    private const string Scope = "replay-tenant";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public enum BackendKind
    {
        InMemory,
        Sqlite,
        TenantScoped
    }

    private static readonly BackendKind[] Kinds = [BackendKind.InMemory, BackendKind.Sqlite, BackendKind.TenantScoped];

    // ---------------------------------------------------------------------------------------------
    // Contract helpers
    // ---------------------------------------------------------------------------------------------

    [TestCase(AgentRunStatus.Failed, true)]
    [TestCase(AgentRunStatus.Cancelled, true)]
    [TestCase(AgentRunStatus.DeadlineExceeded, true)]
    [TestCase(AgentRunStatus.Queued, false)]
    [TestCase(AgentRunStatus.Leased, false)]
    [TestCase(AgentRunStatus.RetryScheduled, false)]
    [TestCase(AgentRunStatus.WaitingForInput, false)]
    [TestCase(AgentRunStatus.Succeeded, false)]
    public void IsReplayable_accepts_only_failed_cancelled_and_deadline_exceeded(AgentRunStatus status, bool expected) =>
        Assert.That(AgentRunReplay.IsReplayable(status), Is.EqualTo(expected));

    [Test]
    public void CreateRequest_keeps_payload_and_scope_and_uses_deterministic_idempotency_key()
    {
        var request = new AgentRunRequest("h", "{\"a\":1}", IdempotencyKey: "original", ScopeKey: "s", MaxAttempts: 7, BatchId: "b", CaseId: "c");
        var record = new AgentRunRecord("run-1", request, AgentRunStatus.Failed, 1, 1, T0, T0);

        var replay = AgentRunReplay.CreateRequest(record, T0.AddMinutes(5));

        Assert.That(replay, Is.EqualTo(request with { IdempotencyKey = "replay:run-1" }));
        Assert.That(AgentRunReplay.CreateIdempotencyKey("run-1"), Is.EqualTo("replay:run-1"));
    }

    [Test]
    public void CreateRequest_preserves_the_deadline_window_from_the_replay_instant()
    {
        // B3: the source was created at T0 with a 10-minute window and expired; the replay gets a fresh 10 minutes.
        var request = new AgentRunRequest("h", "{}", Deadline: T0.AddMinutes(10));
        var record = new AgentRunRecord("run-1", request, AgentRunStatus.DeadlineExceeded, 1, 0, T0, T0.AddMinutes(11));

        var replay = AgentRunReplay.CreateRequest(record, T0.AddMinutes(30));

        Assert.That(replay.Deadline, Is.EqualTo(T0.AddMinutes(40)));
    }

    [TestCase(0)]
    [TestCase(-1)]
    public void CreateRequest_rejects_nonpositive_original_windows(long windowTicks)
    {
        var request = new AgentRunRequest("h", "{}", Deadline: T0.AddTicks(windowTicks));
        var record = new AgentRunRecord("run-1", request, AgentRunStatus.DeadlineExceeded, 1, 0, T0, T0);

        var ex = Assert.Throws<ArgumentException>(
            () => AgentRunReplay.CreateRequest(record, T0.AddMinutes(5)));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain("run-1"));
            Assert.That(ex.Message, Does.Contain("nonpositive execution window"));
        });
    }

    [Test]
    public void CreateRequest_rejects_unrepresentable_rebased_deadline()
    {
        var request = new AgentRunRequest("h", "{}", Deadline: T0.AddMinutes(10));
        var record = new AgentRunRecord("run-1", request, AgentRunStatus.DeadlineExceeded, 1, 0, T0, T0);
        var replayAt = DateTimeOffset.MaxValue.AddMinutes(-5);

        var ex = Assert.Throws<ArgumentOutOfRangeException>(
            () => AgentRunReplay.CreateRequest(record, replayAt));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.ParamName, Is.EqualTo("replayAt"));
            Assert.That(ex.Message, Does.Contain("run-1"));
            Assert.That(ex.Message, Does.Contain("cannot be represented"));
        });
    }

    [Test]
    public void CreateRequest_preserves_a_one_tick_positive_window()
    {
        var request = new AgentRunRequest("h", "{}", Deadline: T0.AddTicks(1));
        var record = new AgentRunRecord("run-1", request, AgentRunStatus.DeadlineExceeded, 1, 0, T0, T0);
        var replayAt = T0.AddMinutes(5);

        var replay = AgentRunReplay.CreateRequest(record, replayAt);

        Assert.That(replay.Deadline, Is.EqualTo(replayAt.AddTicks(1)));
    }

    [Test]
    public void AgentRunQuery_Validate_enforces_MaxLimit()
    {
        Assert.DoesNotThrow(() => new AgentRunQuery(Limit: AgentRunQuery.MaxLimit).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new AgentRunQuery(Limit: AgentRunQuery.MaxLimit + 1).Validate());
    }

    // ---------------------------------------------------------------------------------------------
    // Per-backend semantics
    // ---------------------------------------------------------------------------------------------

    [TestCaseSource(nameof(Kinds))]
    public async Task ReplayAsync_is_idempotent(BackendKind kind)
    {
        await using var fixture = Fixture.Create(kind);
        var failed = await fixture.SeedAsync(AgentRunStatus.Failed);

        var first = await fixture.ControlPlane.ReplayAsync(failed);
        var second = await fixture.ControlPlane.ReplayAsync(failed);

        Assert.Multiple(() =>
        {
            Assert.That(first!.WasDeduplicated, Is.False);
            Assert.That(second!.RunId, Is.EqualTo(first.RunId));
            Assert.That(second.WasDeduplicated, Is.True);
        });
        Assert.That(await fixture.CountAsync(), Is.EqualTo(2), "Exactly one replay run must exist.");
    }

    [TestCaseSource(nameof(Kinds))]
    public async Task Replay_of_nonpositive_source_window_throws_without_submitting(BackendKind kind)
    {
        await using var fixture = Fixture.Create(kind);
        var now = fixture.Clock.GetUtcNow();
        var submission = await fixture.Backend.SubmitAsync(
            new AgentRunRequest("h", "{}", ScopeKey: Scope, Deadline: now));

        var lease = await fixture.Backend.ClaimAsync("seed-worker", TimeSpan.FromMinutes(1));
        Assert.That(lease, Is.Null, "The zero-window source must expire during the claim sweep.");
        var source = await fixture.Backend.GetAsync(submission.RunId);
        Assert.That(source!.Status, Is.EqualTo(AgentRunStatus.DeadlineExceeded));
        var countBefore = await fixture.CountAsync();

        var single = Assert.ThrowsAsync<ArgumentException>(
            async () => await fixture.ControlPlane.ReplayAsync(submission.RunId));
        var countAfterSingle = await fixture.CountAsync();
        var batch = Assert.ThrowsAsync<ArgumentException>(
            async () => await fixture.ControlPlane.ReplayBatchAsync(new AgentRunQuery(ScopeKey: Scope)));
        var countAfterBatch = await fixture.CountAsync();

        Assert.Multiple(() =>
        {
            Assert.That(single!.Message, Does.Contain("nonpositive execution window"));
            Assert.That(batch!.Message, Is.EqualTo(single.Message));
            Assert.That(countAfterSingle, Is.EqualTo(countBefore));
            Assert.That(countAfterBatch, Is.EqualTo(countBefore));
        });
    }

    [TestCaseSource(nameof(Kinds))]
    public async Task ReplayBatchAsync_is_idempotent_across_calls(BackendKind kind)
    {
        await using var fixture = Fixture.Create(kind);
        var a = await fixture.SeedAsync(AgentRunStatus.Failed);
        var b = await fixture.SeedAsync(AgentRunStatus.Cancelled);
        var filter = new AgentRunQuery(ScopeKey: Scope, CreatedBefore: fixture.Clock.GetUtcNow().AddTicks(1));

        var first = await fixture.ControlPlane.ReplayBatchAsync(filter);
        var second = await fixture.ControlPlane.ReplayBatchAsync(filter);

        Assert.Multiple(() =>
        {
            Assert.That(first.Replayed.Select(r => r.SourceRunId), Is.EqualTo(new[] { b, a }));
            Assert.That(first.Replayed.Select(r => r.Submission.WasDeduplicated), Is.All.False);
            Assert.That(second.Replayed.Select(r => r.Submission.RunId), Is.EqualTo(first.Replayed.Select(r => r.Submission.RunId)));
            Assert.That(second.Replayed.Select(r => r.Submission.WasDeduplicated), Is.All.True);
            Assert.That(first.NextPage, Is.Null);
            Assert.That(first.AdmissionRejection, Is.Null);
        });
        Assert.That(await fixture.CountAsync(), Is.EqualTo(4));
    }

    [TestCaseSource(nameof(Kinds))]
    public async Task ReplayBatchAsync_skips_non_replayable_runs_before_applying_the_limit(BackendKind kind)
    {
        await using var fixture = Fixture.Create(kind);
        var olderFailed1 = await fixture.SeedAsync(AgentRunStatus.Failed);
        var olderFailed2 = await fixture.SeedAsync(AgentRunStatus.DeadlineExceeded);
        for (var i = 0; i < 3; i++)
            await fixture.SeedAsync(AgentRunStatus.Succeeded);
        await fixture.SeedAsync(AgentRunStatus.Queued);

        var result = await fixture.ControlPlane.ReplayBatchAsync(new AgentRunQuery(ScopeKey: Scope, Limit: 2));

        Assert.That(result.Replayed.Select(r => r.SourceRunId), Is.EqualTo(new[] { olderFailed2, olderFailed1 }));
    }

    [TestCaseSource(nameof(Kinds))]
    public async Task ReplayBatchAsync_NextPage_resumes_and_replays_every_run_exactly_once(BackendKind kind)
    {
        await using var fixture = Fixture.Create(kind);
        var expected = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            expected.Add(await fixture.SeedAsync(AgentRunStatus.Failed));
            if (i % 2 == 0)
                await fixture.SeedAsync(AgentRunStatus.Succeeded);
        }

        var seen = new List<string>();
        AgentRunQuery? next = new(ScopeKey: Scope, Limit: 3);
        var calls = 0;
        while (next is not null)
        {
            Assert.That(++calls, Is.LessThanOrEqualTo(4), "Paging must terminate.");
            var page = await fixture.ControlPlane.ReplayBatchAsync(next);
            Assert.That(page.Replayed.Select(r => r.Submission.WasDeduplicated), Is.All.False);
            seen.AddRange(page.Replayed.Select(r => r.SourceRunId));
            next = page.NextPage;
        }

        expected.Reverse();
        Assert.That(seen, Is.EqualTo(expected), "Newest first, each source exactly once, replay runs never re-replayed.");
    }

    [TestCaseSource(nameof(Kinds))]
    public async Task ReplayBatchAsync_returns_partial_result_and_resumable_NextPage_on_admission_rejection(BackendKind kind)
    {
        var quotas = new MutableQuotaProvider();
        await using var fixture = Fixture.Create(kind, new AgentRunBackendOptions { QuotaProvider = quotas });
        var oldest = await fixture.SeedAsync(AgentRunStatus.Failed);
        var middle = await fixture.SeedAsync(AgentRunStatus.Failed);
        var newest = await fixture.SeedAsync(AgentRunStatus.Failed);
        quotas.MaxOutstanding = 1;

        var stopped = await fixture.ControlPlane.ReplayBatchAsync(new AgentRunQuery(ScopeKey: Scope, Status: AgentRunStatus.Failed));

        Assert.Multiple(() =>
        {
            Assert.That(stopped.Replayed.Select(r => r.SourceRunId), Is.EqualTo(new[] { newest }));
            Assert.That(stopped.AdmissionRejection, Is.Not.Null.And.Not.Empty);
            Assert.That(stopped.NextPage, Is.Not.Null);
        });

        quotas.MaxOutstanding = null;
        var resumed = await fixture.ControlPlane.ReplayBatchAsync(stopped.NextPage!);

        Assert.Multiple(() =>
        {
            Assert.That(resumed.Replayed.Select(r => r.SourceRunId), Is.EqualTo(new[] { middle, oldest }),
                "NextPage must include the rejected run and nothing already replayed.");
            Assert.That(resumed.AdmissionRejection, Is.Null);
        });
    }

    [TestCaseSource(nameof(Kinds))]
    public async Task ReplayBatchAsync_with_non_replayable_status_returns_empty_without_listing(BackendKind kind)
    {
        await using var fixture = Fixture.Create(kind);
        await fixture.SeedAsync(AgentRunStatus.Succeeded);
        var counting = new CountingControlPlane(fixture.ControlPlane);

        var result = await AgentRunReplay.ReplayBatchAsync(counting, fixture.Backend, new AgentRunQuery(ScopeKey: Scope, Status: AgentRunStatus.Succeeded));

        Assert.Multiple(() =>
        {
            Assert.That(result.Replayed, Is.Empty);
            Assert.That(result.NextPage, Is.Null);
            Assert.That(counting.ListCalls, Is.Zero);
        });
    }

    [TestCaseSource(nameof(Kinds))]
    public async Task ReplayBatchAsync_submits_from_listed_records_without_per_run_reads(BackendKind kind)
    {
        await using var fixture = Fixture.Create(kind);
        for (var i = 0; i < 5; i++)
            await fixture.SeedAsync(AgentRunStatus.Failed);
        var counting = new CountingControlPlane(fixture.ControlPlane);
        var submitter = new CountingBackend(fixture.Backend);

        var result = await AgentRunReplay.ReplayBatchAsync(counting, submitter, new AgentRunQuery(ScopeKey: Scope, Status: AgentRunStatus.Failed));

        Assert.Multiple(() =>
        {
            Assert.That(result.Replayed, Has.Count.EqualTo(5));
            Assert.That(counting.ListCalls, Is.EqualTo(1));
            Assert.That(counting.ReplayCalls, Is.Zero);
            Assert.That(submitter.GetCalls, Is.Zero);
            Assert.That(submitter.SubmitCalls, Is.EqualTo(5));
        });
    }

    [Test]
    public async Task ReplayBatchAsync_scan_is_bounded_and_resumable_when_no_runs_are_replayable()
    {
        await using var fixture = Fixture.Create(BackendKind.InMemory);
        const int seeded = (5 * AgentRunQuery.MaxLimit) + 10;
        for (var i = 0; i < seeded; i++)
            await fixture.Backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: Scope));
        var counting = new CountingControlPlane(fixture.ControlPlane);

        var result = await AgentRunReplay.ReplayBatchAsync(counting, fixture.Backend, new AgentRunQuery(ScopeKey: Scope, Limit: 1));

        Assert.Multiple(() =>
        {
            Assert.That(result.Replayed, Is.Empty);
            Assert.That(counting.RowsListed, Is.LessThanOrEqualTo(5 * AgentRunQuery.MaxLimit));
            Assert.That(result.NextPage, Is.Not.Null, "A bounded scan that did not reach the end must be resumable.");
        });

        var rest = await AgentRunReplay.ReplayBatchAsync(counting, fixture.Backend, result.NextPage!);
        Assert.That(rest.NextPage, Is.Null);
        Assert.That(counting.RowsListed, Is.EqualTo(seeded), "Resuming must continue where the bounded scan stopped.");
    }

    [Test]
    public async Task TenantScoped_ReplayBatchAsync_replays_only_the_callers_runs()
    {
        await using var fixture = Fixture.Create(BackendKind.InMemory);
        var own = await fixture.SeedAsync(AgentRunStatus.Failed);
        var otherScoped = new TenantScopedRunBackend(fixture.Backend, "other");
        var otherSubmission = await otherScoped.SubmitAsync(new AgentRunRequest("h", "{}"));
        var lease = await fixture.Backend.ClaimAsync("w", TimeSpan.FromMinutes(1));
        Assert.That(lease!.RunId, Is.EqualTo(otherSubmission.RunId));
        await fixture.Backend.FailAsync(lease, new AgentRunFailure("x", "y", Retryable: false));

        var scoped = new TenantScopedRunBackend(fixture.Backend, Scope);
        var result = await scoped.ReplayBatchAsync(new AgentRunQuery(ScopeKey: "other"));

        Assert.That(result.Replayed.Select(r => r.SourceRunId), Is.EqualTo(new[] { own }));
        Assert.That(result.NextPage?.ScopeKey ?? Scope, Is.EqualTo(Scope));
    }

    [Test]
    [Category("Docker")]
    public async Task Postgres_replay_is_idempotent_filters_before_limit_and_survives_admission_rejection()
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
            var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
            var typeInfo = (JsonTypeInfo<AgentRunRecord>)jsonOptions.GetTypeInfo(typeof(AgentRunRecord));
            var clock = new ManualTimeProvider(T0);
            var quotas = new MutableQuotaProvider();
            await using var backend = new PostgresAgentRunBackend(container.GetConnectionString(), typeInfo, clock, new AgentRunBackendOptions { QuotaProvider = quotas });
            await backend.EnsureSchemaAsync();
            var fixture = new Fixture(backend, backend, clock, cleanup: null);

            var oldest = await fixture.SeedAsync(AgentRunStatus.Failed);
            var middle = await fixture.SeedAsync(AgentRunStatus.Cancelled);
            var newest = await fixture.SeedAsync(AgentRunStatus.Failed);
            await fixture.SeedAsync(AgentRunStatus.Succeeded);

            // Status before limit: newest run is Succeeded, so Limit 1 must still replay a run.
            var single = await backend.ReplayBatchAsync(new AgentRunQuery(ScopeKey: Scope, Limit: 1));
            Assert.That(single.Replayed.Select(r => r.SourceRunId), Is.EqualTo(new[] { newest }));

            // Admission: one outstanding run (the replay above) fills the scope; idempotent re-replay is still allowed.
            quotas.MaxOutstanding = 1;
            var stopped = await backend.ReplayBatchAsync(new AgentRunQuery(ScopeKey: Scope));
            Assert.Multiple(() =>
            {
                Assert.That(stopped.Replayed.Select(r => r.SourceRunId), Is.EqualTo(new[] { newest }));
                Assert.That(stopped.Replayed[0].Submission.WasDeduplicated, Is.True);
                Assert.That(stopped.AdmissionRejection, Is.Not.Null);
            });

            quotas.MaxOutstanding = null;
            var resumed = await backend.ReplayBatchAsync(stopped.NextPage!);
            Assert.That(resumed.Replayed.Select(r => r.SourceRunId), Is.EqualTo(new[] { middle, oldest }));
            Assert.That(await fixture.CountAsync(), Is.EqualTo(7), "4 seeded + exactly 3 replays.");
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Fixture
    // ---------------------------------------------------------------------------------------------

    private sealed class Fixture(
        IAgentRunBackend backend,
        IAgentRunControlPlane controlPlane,
        ManualTimeProvider clock,
        Action? cleanup,
        IAgentRunBackend? worker = null)
        : IAsyncDisposable
    {
        public IAgentRunBackend Backend { get; } = backend;

        /// <summary>Unscoped backend used to drive seeded runs through the worker lifecycle.</summary>
        private IAgentRunBackend Worker { get; } = worker ?? backend;

        public IAgentRunControlPlane ControlPlane { get; } = controlPlane;

        public ManualTimeProvider Clock { get; } = clock;

        public static Fixture Create(BackendKind kind, AgentRunBackendOptions? options = null)
        {
            var clock = new ManualTimeProvider(T0);
            switch (kind)
            {
                case BackendKind.InMemory:
                {
                    var backend = new InMemoryAgentRunBackend(clock, options);
                    return new Fixture(backend, backend, clock, cleanup: null);
                }
                case BackendKind.TenantScoped:
                {
                    var inner = new InMemoryAgentRunBackend(clock, options);
                    var scoped = new TenantScopedRunBackend(inner, Scope);
                    return new Fixture(scoped, scoped, clock, cleanup: null, worker: inner);
                }
                case BackendKind.Sqlite:
                {
                    var path = Path.Combine(Path.GetTempPath(), $"myagents-replay-{Guid.NewGuid():N}.db");
                    var backend = new SqliteAgentRunBackend(path, clock, options);
                    return new Fixture(backend, backend, clock, () =>
                    {
                        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                        try { File.Delete(path); } catch (IOException) { /* best-effort cleanup */ }
                    });
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind));
            }
        }

        /// <summary>Creates one run in <see cref="Scope"/> one second after the previous one and drives it to <paramref name="status"/>.</summary>
        public async Task<string> SeedAsync(AgentRunStatus status)
        {
            Clock.Advance(TimeSpan.FromSeconds(1));
            var deadline = status == AgentRunStatus.DeadlineExceeded ? Clock.GetUtcNow().AddMilliseconds(500) : (DateTimeOffset?)null;
            var submission = await Backend.SubmitAsync(new AgentRunRequest("h", $"{{\"seed\":\"{status}\"}}", ScopeKey: Scope, Deadline: deadline));
            if (status == AgentRunStatus.DeadlineExceeded)
            {
                // Let the deadline elapse; the next claim sweep moves the queued run to DeadlineExceeded.
                Clock.Advance(TimeSpan.FromSeconds(1));
                Assert.That(await Worker.ClaimAsync("seed-worker", TimeSpan.FromMinutes(1)), Is.Null);
                Assert.That((await Backend.GetAsync(submission.RunId))!.Status, Is.EqualTo(AgentRunStatus.DeadlineExceeded));
                return submission.RunId;
            }

            if (status == AgentRunStatus.Queued)
                return submission.RunId;
            if (status == AgentRunStatus.Cancelled)
            {
                Assert.That(await Backend.CancelAsync(submission.RunId), Is.True);
                return submission.RunId;
            }

            var lease = await Worker.ClaimAsync("seed-worker", TimeSpan.FromMinutes(1));
            Assert.That(lease?.RunId, Is.EqualTo(submission.RunId), "Seed precondition: only one queued run at a time.");
            var transitioned = status switch
            {
                AgentRunStatus.Failed => await Worker.FailAsync(lease!, new AgentRunFailure("seed", "seeded", Retryable: false)),
                AgentRunStatus.Succeeded => await Worker.CompleteAsync(lease!, "{}"),
                _ => throw new ArgumentOutOfRangeException(nameof(status))
            };
            Assert.That(transitioned, Is.True);
            return submission.RunId;
        }

        public async Task<int> CountAsync() =>
            (await ControlPlane.ListRunsAsync(new AgentRunQuery(ScopeKey: Scope, Limit: AgentRunQuery.MaxLimit))).Count;

        public ValueTask DisposeAsync()
        {
            cleanup?.Invoke();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MutableQuotaProvider : IAgentTenantQuotaProvider
    {
        public int? MaxOutstanding { get; set; }

        public ValueTask<AgentTenantQuota?> GetQuotaAsync(string scopeKey, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<AgentTenantQuota?>(new AgentTenantQuota(MaxOutstandingRuns: MaxOutstanding));
    }

    private sealed class CountingControlPlane(IAgentRunControlPlane inner) : IAgentRunControlPlane
    {
        public int ListCalls { get; private set; }

        public int RowsListed { get; private set; }

        public int ReplayCalls { get; private set; }

        public async ValueTask<IReadOnlyList<AgentRunRecord>> ListRunsAsync(AgentRunQuery query, CancellationToken cancellationToken = default)
        {
            ListCalls++;
            var rows = await inner.ListRunsAsync(query, cancellationToken);
            RowsListed += rows.Count;
            return rows;
        }

        public ValueTask<IReadOnlyList<AgentScopeQueueDepth>> GetQueueDepthsAsync(string? scopeKey = null, CancellationToken cancellationToken = default) =>
            inner.GetQueueDepthsAsync(scopeKey, cancellationToken);

        public ValueTask<AgentRunSubmission?> ReplayAsync(string runId, CancellationToken cancellationToken = default)
        {
            ReplayCalls++;
            return inner.ReplayAsync(runId, cancellationToken);
        }

        public ValueTask<AgentRunReplayBatchResult> ReplayBatchAsync(AgentRunQuery filter, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The shared helper must not recurse into the control plane.");
    }

    private sealed class CountingBackend(IAgentRunBackend inner) : IAgentRunBackend
    {
        public int GetCalls { get; private set; }

        public int SubmitCalls { get; private set; }

        public ValueTask<AgentRunSubmission> SubmitAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            SubmitCalls++;
            return inner.SubmitAsync(request, cancellationToken);
        }

        public ValueTask<AgentRunRecord?> GetAsync(string runId, CancellationToken cancellationToken = default)
        {
            GetCalls++;
            return inner.GetAsync(runId, cancellationToken);
        }

        public ValueTask<AgentRunLease?> ClaimAsync(string workerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default) =>
            inner.ClaimAsync(workerId, leaseDuration, cancellationToken);

        public ValueTask<AgentRunLeaseRenewal> RenewLeaseAsync(AgentRunLease lease, TimeSpan leaseDuration, CancellationToken cancellationToken = default) =>
            inner.RenewLeaseAsync(lease, leaseDuration, cancellationToken);

        public ValueTask<bool> SaveCheckpointAsync(AgentRunLease lease, string checkpointJson, CancellationToken cancellationToken = default) =>
            inner.SaveCheckpointAsync(lease, checkpointJson, cancellationToken);

        public ValueTask<bool> CompleteAsync(AgentRunLease lease, string? outputJson = null, CancellationToken cancellationToken = default) =>
            inner.CompleteAsync(lease, outputJson, cancellationToken);

        public ValueTask<bool> WaitForInputAsync(AgentRunLease lease, string checkpointJson, string pendingInputDescription, CancellationToken cancellationToken = default) =>
            inner.WaitForInputAsync(lease, checkpointJson, pendingInputDescription, cancellationToken);

        public ValueTask<bool> ResumeAsync(string runId, string resumeInputJson, CancellationToken cancellationToken = default) =>
            inner.ResumeAsync(runId, resumeInputJson, cancellationToken);

        public ValueTask<bool> RetryAsync(AgentRunLease lease, AgentRunFailure failure, TimeSpan retryDelay, CancellationToken cancellationToken = default) =>
            inner.RetryAsync(lease, failure, retryDelay, cancellationToken);

        public ValueTask<bool> FailAsync(AgentRunLease lease, AgentRunFailure failure, CancellationToken cancellationToken = default) =>
            inner.FailAsync(lease, failure, cancellationToken);

        public ValueTask<bool> CancelAsync(string runId, CancellationToken cancellationToken = default) =>
            inner.CancelAsync(runId, cancellationToken);
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}
