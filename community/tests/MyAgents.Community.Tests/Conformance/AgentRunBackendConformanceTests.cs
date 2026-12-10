using MyAgents.Core.Execution;
using NUnit.Framework;

namespace MyAgents.Community.Tests.Conformance;

/// <summary>
/// RFC 0011 §6.1: one lifecycle specification, executed against every <see cref="IAgentRunBackend"/> so the
/// implementations cannot drift apart again. Each concrete fixture supplies a backend and a store reset hook;
/// every assertion below encodes the semantics the durable-run contract promises, not what one backend happens
/// to do today.
/// </summary>
public abstract class AgentRunBackendConformanceTests
{
    private static readonly TimeSpan DefaultLease = TimeSpan.FromMinutes(5);
    private readonly List<IAgentRunBackend> _backends = [];

    /// <summary>Creates a backend over a store that <see cref="ResetStoreAsync"/> has just emptied.</summary>
    protected abstract ValueTask<IAgentRunBackend> CreateBackendAsync(
        AgentRunBackendOptions? options = null,
        TimeProvider? clock = null);

    /// <summary>Empties the durable store before each test. Backends with no shared store need no work.</summary>
    protected virtual ValueTask ResetStoreAsync() => ValueTask.CompletedTask;

    /// <summary>Removes anything <see cref="ResetStoreAsync"/> allocated for the test that just finished.</summary>
    protected virtual ValueTask CleanupStoreAsync() => ValueTask.CompletedTask;

    [SetUp]
    public async Task ConformanceSetUp() => await ResetStoreAsync().ConfigureAwait(false);

    [TearDown]
    public async Task ConformanceTearDown()
    {
        foreach (var backend in _backends)
        {
            if (backend is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else if (backend is IDisposable disposable)
                disposable.Dispose();
        }

        _backends.Clear();
        await CleanupStoreAsync().ConfigureAwait(false);
    }

    /// <summary>Creates a backend for the current test and disposes it during teardown.</summary>
    protected async ValueTask<IAgentRunBackend> BackendAsync(
        AgentRunBackendOptions? options = null,
        TimeProvider? clock = null)
    {
        var backend = await CreateBackendAsync(options, clock).ConfigureAwait(false);
        _backends.Add(backend);
        return backend;
    }

    /// <summary>Creates a second backend over the same store, as a second process would.</summary>
    protected ValueTask<IAgentRunBackend> PeerBackendAsync(
        AgentRunBackendOptions? options = null,
        TimeProvider? clock = null) => BackendAsync(options, clock);

    protected static AgentRunRequest Request(
        string handlerId = "handler",
        string inputJson = "{}",
        string? scopeKey = null,
        int maxAttempts = 3,
        DateTimeOffset? deadline = null,
        string? idempotencyKey = null,
        string? batchId = null,
        string? caseId = null)
        => new(handlerId, inputJson, idempotencyKey, scopeKey, deadline, maxAttempts, batchId, caseId);

    protected static IAgentRunControlPlane ControlPlane(IAgentRunBackend backend) =>
        backend as IAgentRunControlPlane
        ?? throw new AssertionException($"{backend.GetType().Name} must implement {nameof(IAgentRunControlPlane)}.");

    protected static IAgentRunBatchCatalog BatchCatalog(IAgentRunBackend backend) =>
        backend as IAgentRunBatchCatalog
        ?? throw new AssertionException($"{backend.GetType().Name} must implement {nameof(IAgentRunBatchCatalog)}.");

    protected static IAgentRunBatchController BatchController(IAgentRunBackend backend) =>
        backend as IAgentRunBatchController
        ?? throw new AssertionException($"{backend.GetType().Name} must implement {nameof(IAgentRunBatchController)}.");

    protected static async ValueTask<AgentRunLease> ClaimRequiredAsync(
        IAgentRunBackend backend,
        string workerId = "worker-1",
        AgentRunClaimFilter? filter = null,
        TimeSpan? leaseDuration = null)
    {
        var lease = await backend.ClaimAsync(workerId, leaseDuration ?? DefaultLease, filter).ConfigureAwait(false);
        Assert.That(lease, Is.Not.Null, "A queued run should be claimable.");
        return lease!;
    }

    // ---------------------------------------------------------------------------------------------------------
    // Core lifecycle
    // ---------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Submit_claim_checkpoint_renew_complete_roundtrip_persists_every_field()
    {
        var clock = new ConformanceClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var backend = await BackendAsync(clock: clock).ConfigureAwait(false);

        var submission = await backend.SubmitAsync(Request(inputJson: "{\"item\":1}")).ConfigureAwait(false);
        Assert.That(submission.WasDeduplicated, Is.False);

        var queued = await backend.GetAsync(submission.RunId).ConfigureAwait(false);
        Assert.That(queued!.Status, Is.EqualTo(AgentRunStatus.Queued));
        Assert.That(queued.Attempt, Is.Zero);

        var lease = await ClaimRequiredAsync(backend).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(lease.RunId, Is.EqualTo(submission.RunId));
            Assert.That(lease.Attempt, Is.EqualTo(1));
            Assert.That(lease.WorkerId, Is.EqualTo("worker-1"));
            Assert.That(lease.FencingToken, Is.GreaterThan(0));
            Assert.That(lease.LeaseExpiresAt, Is.EqualTo(clock.GetUtcNow() + DefaultLease));
        });

        Assert.That(await backend.SaveCheckpointAsync(lease, "{\"step\":1}").ConfigureAwait(false), Is.True);

        var checkpointed = await backend.GetAsync(submission.RunId).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(checkpointed!.Status, Is.EqualTo(AgentRunStatus.Leased));
            // P9: the persisted record must be readable, not duplicated under PascalCase and camelCase keys.
            Assert.That(checkpointed.CheckpointJson, Is.EqualTo("{\"step\":1}"));
            Assert.That(checkpointed.WorkerId, Is.EqualTo("worker-1"));
        });

        clock.Advance(TimeSpan.FromMinutes(1));
        var renewal = await backend.RenewLeaseAsync(lease, DefaultLease).ConfigureAwait(false);
        Assert.That(renewal.LeaseIsValid, Is.True);
        Assert.That(renewal.CancellationRequested, Is.False);
        Assert.That(await backend.GetAsync(submission.RunId).ConfigureAwait(false),
            Has.Property(nameof(AgentRunRecord.LeaseExpiresAt)).EqualTo(clock.GetUtcNow() + DefaultLease));

        Assert.That(await backend.CompleteAsync(lease, "{\"out\":1}").ConfigureAwait(false), Is.True);

        var completed = await backend.GetAsync(submission.RunId).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(completed!.Status, Is.EqualTo(AgentRunStatus.Succeeded));
            Assert.That(completed.OutputJson, Is.EqualTo("{\"out\":1}"));
            Assert.That(completed.CheckpointJson, Is.EqualTo("{\"step\":1}"));
            Assert.That(completed.WorkerId, Is.Null);
            Assert.That(completed.LeaseId, Is.Null);
            Assert.That(completed.FencingToken, Is.Null);
        });
    }

    [Test]
    public async Task Stale_lease_from_a_replaced_worker_cannot_write()
    {
        var clock = new ConformanceClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var backend = await BackendAsync(clock: clock).ConfigureAwait(false);
        var submission = await backend.SubmitAsync(Request()).ConfigureAwait(false);

        var stale = await ClaimRequiredAsync(backend, "worker-a", leaseDuration: TimeSpan.FromSeconds(10))
            .ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(11));
        var current = await ClaimRequiredAsync(backend, "worker-b", leaseDuration: TimeSpan.FromSeconds(10))
            .ConfigureAwait(false);
        Assert.That(current.FencingToken, Is.GreaterThan(stale.FencingToken));

        var staleRenewal = await backend.RenewLeaseAsync(stale, DefaultLease).ConfigureAwait(false);
        var staleCheckpoint = await backend.SaveCheckpointAsync(stale, "{\"stale\":true}").ConfigureAwait(false);
        var staleWait = await backend.WaitForInputAsync(stale, "{\"stale\":true}", "stale").ConfigureAwait(false);
        var staleComplete = await backend.CompleteAsync(stale, "{\"stale\":true}").ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(staleRenewal.LeaseIsValid, Is.False);
            Assert.That(staleCheckpoint, Is.False);
            Assert.That(staleWait, Is.False);
            Assert.That(staleComplete, Is.False);
        });
        Assert.That(await backend.CompleteAsync(current, "{\"ok\":true}").ConfigureAwait(false), Is.True);

        var record = await backend.GetAsync(submission.RunId).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(record!.Status, Is.EqualTo(AgentRunStatus.Succeeded));
            Assert.That(record.OutputJson, Is.EqualTo("{\"ok\":true}"));
        });
    }

    [Test]
    public async Task Idempotent_submit_deduplicates_within_a_scope_and_rejects_payload_changes()
    {
        var backend = await BackendAsync().ConfigureAwait(false);
        var request = Request(scopeKey: "tenant-a", idempotencyKey: "request-42", maxAttempts: 2);

        var first = await backend.SubmitAsync(request).ConfigureAwait(false);
        var duplicate = await backend.SubmitAsync(request with { MaxAttempts = 5 }).ConfigureAwait(false);
        var otherScope = await backend.SubmitAsync(request with { ScopeKey = "tenant-b" }).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(duplicate.RunId, Is.EqualTo(first.RunId));
            Assert.That(duplicate.WasDeduplicated, Is.True);
            Assert.That(otherScope.RunId, Is.Not.EqualTo(first.RunId));
            Assert.That(otherScope.WasDeduplicated, Is.False);
        });
        Assert.ThrowsAsync<AgentRunIdempotencyConflictException>(async () =>
            await backend.SubmitAsync(request with { InputJson = "{\"item\":2}" }).ConfigureAwait(false));
    }

    // ---------------------------------------------------------------------------------------------------------
    // Claiming: routing, limits, deadlines
    // ---------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Claim_honors_the_handler_filter()
    {
        var backend = await BackendAsync().ConfigureAwait(false);
        await backend.SubmitAsync(Request(handlerId: "beta")).ConfigureAwait(false);

        Assert.That(
            await backend.ClaimAsync("worker-a", DefaultLease, new AgentRunClaimFilter(["alpha"])).ConfigureAwait(false),
            Is.Null,
            "B1: a worker that serves only 'alpha' must not claim a 'beta' run.");

        var lease = await ClaimRequiredAsync(backend, "worker-a", new AgentRunClaimFilter(["beta"]))
            .ConfigureAwait(false);
        Assert.That(lease.Request.HandlerId, Is.EqualTo("beta"));
    }

    [Test]
    public async Task Claim_honors_the_scope_filter()
    {
        var backend = await BackendAsync().ConfigureAwait(false);
        await backend.SubmitAsync(Request(scopeKey: "tenant-a")).ConfigureAwait(false);

        Assert.That(
            await backend.ClaimAsync("worker-a", DefaultLease, new AgentRunClaimFilter(ScopeKey: "tenant-b"))
                .ConfigureAwait(false),
            Is.Null,
            "B1: a tenant-scoped worker must not claim another tenant's run.");

        var lease = await ClaimRequiredAsync(backend, "worker-a", new AgentRunClaimFilter(ScopeKey: "tenant-a"))
            .ConfigureAwait(false);
        Assert.That(lease.Request.ScopeKey, Is.EqualTo("tenant-a"));
    }

    [Test]
    public async Task Admission_limit_counts_every_nonterminal_run_and_ignores_terminal_ones()
    {
        var backend = await BackendAsync(new AgentRunBackendOptions { MaxOutstandingRunsPerScope = 2 })
            .ConfigureAwait(false);

        await backend.SubmitAsync(Request(scopeKey: "t1")).ConfigureAwait(false);
        await backend.SubmitAsync(Request(scopeKey: "t1")).ConfigureAwait(false);
        Assert.ThrowsAsync<AgentRunAdmissionRejectedException>(async () =>
            await backend.SubmitAsync(Request(scopeKey: "t1")).ConfigureAwait(false));

        // P2: a run waiting for input is still outstanding, so the scope stays full.
        var waitingLease = await ClaimRequiredAsync(backend).ConfigureAwait(false);
        Assert.That(await backend.WaitForInputAsync(waitingLease, "{}", "approval").ConfigureAwait(false), Is.True);
        Assert.ThrowsAsync<AgentRunAdmissionRejectedException>(async () =>
            await backend.SubmitAsync(Request(scopeKey: "t1")).ConfigureAwait(false));

        // P2: once a run reaches a terminal state it no longer counts, so the scope admits again.
        var queuedLease = await ClaimRequiredAsync(backend).ConfigureAwait(false);
        Assert.That(await backend.CompleteAsync(queuedLease).ConfigureAwait(false), Is.True);
        await backend.SubmitAsync(Request(scopeKey: "t1")).ConfigureAwait(false);

        // Admission is per scope.
        await backend.SubmitAsync(Request(scopeKey: "t2")).ConfigureAwait(false);
        await backend.SubmitAsync(Request(scopeKey: "t2")).ConfigureAwait(false);
    }

    [Test]
    public async Task Admission_limit_treats_an_unscoped_run_as_its_own_group()
    {
        var backend = await BackendAsync(new AgentRunBackendOptions { MaxOutstandingRunsPerScope = 1 })
            .ConfigureAwait(false);

        await backend.SubmitAsync(Request()).ConfigureAwait(false);
        Assert.ThrowsAsync<AgentRunAdmissionRejectedException>(async () =>
            await backend.SubmitAsync(Request()).ConfigureAwait(false));

        await backend.SubmitAsync(Request(scopeKey: "tenant-a")).ConfigureAwait(false);
    }

    [Test]
    public async Task Leased_limit_is_resolved_per_tenant()
    {
        var quotas = new InMemoryAgentTenantQuotaProvider(new Dictionary<string, AgentTenantQuota>
        {
            ["tenant-a"] = new(MaxLeasedRuns: 1),
        });
        var backend = await BackendAsync(new AgentRunBackendOptions { QuotaProvider = quotas }).ConfigureAwait(false);

        await backend.SubmitAsync(Request(scopeKey: "tenant-a")).ConfigureAwait(false);
        await backend.SubmitAsync(Request(scopeKey: "tenant-a")).ConfigureAwait(false);
        await backend.SubmitAsync(Request(scopeKey: "tenant-b")).ConfigureAwait(false);

        Assert.That(await backend.ClaimAsync("worker-1", DefaultLease).ConfigureAwait(false), Is.Not.Null);

        var blocked = await backend.ClaimAsync("worker-2", DefaultLease,
            new AgentRunClaimFilter(ScopeKey: "tenant-a")).ConfigureAwait(false);
        Assert.That(blocked, Is.Null, "B2: tenant-a is limited to one leased run.");

        var otherTenant = await ClaimRequiredAsync(backend, "worker-2",
            new AgentRunClaimFilter(ScopeKey: "tenant-b")).ConfigureAwait(false);
        Assert.That(otherTenant.Request.ScopeKey, Is.EqualTo("tenant-b"));
    }

    [Test]
    public async Task Claim_expires_runs_whose_deadline_passed()
    {
        var clock = new ConformanceClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var backend = await BackendAsync(clock: clock).ConfigureAwait(false);
        var deadline = clock.GetUtcNow().AddMinutes(1);
        var submission = await backend.SubmitAsync(Request(deadline: deadline)).ConfigureAwait(false);

        clock.Advance(TimeSpan.FromMinutes(2));

        Assert.That(await backend.ClaimAsync("worker-1", DefaultLease).ConfigureAwait(false), Is.Null,
            "P10: an expired run must not be claimed.");
        var record = await backend.GetAsync(submission.RunId).ConfigureAwait(false);
        Assert.That(record!.Status, Is.EqualTo(AgentRunStatus.DeadlineExceeded));
    }

    [Test]
    public async Task Deadline_with_a_non_zero_offset_is_accepted_and_stored_as_the_same_instant()
    {
        var backend = await BackendAsync().ConfigureAwait(false);
        // A non-zero offset is the same instant as its UTC form; backends must normalize, not reject it (P11).
        var deadline = DateTimeOffset.UtcNow.AddMinutes(30).ToOffset(TimeSpan.FromHours(2));

        var submission = await backend.SubmitAsync(Request(deadline: deadline)).ConfigureAwait(false);
        var record = await backend.GetAsync(submission.RunId).ConfigureAwait(false);

        Assert.That(record!.Request.Deadline!.Value.ToUniversalTime(), Is.EqualTo(deadline.ToUniversalTime()));
        Assert.That(await backend.ClaimAsync("worker-1", DefaultLease).ConfigureAwait(false), Is.Not.Null);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Failure, retry and waiting
    // ---------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Retry_schedules_attempts_until_the_attempt_limit_is_exhausted()
    {
        var clock = new ConformanceClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var backend = await BackendAsync(clock: clock).ConfigureAwait(false);
        var submission = await backend.SubmitAsync(Request(maxAttempts: 2)).ConfigureAwait(false);
        var failure = new AgentRunFailure("handler_failed", "boom");

        var firstLease = await ClaimRequiredAsync(backend).ConfigureAwait(false);
        Assert.That(await backend.RetryAsync(firstLease, failure, TimeSpan.Zero).ConfigureAwait(false), Is.True);

        var scheduled = await backend.GetAsync(submission.RunId).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(scheduled!.Status, Is.EqualTo(AgentRunStatus.RetryScheduled));
            Assert.That(scheduled.FailureCount, Is.EqualTo(1));
            Assert.That(scheduled.FailureCode, Is.EqualTo("handler_failed"));
            Assert.That(scheduled.WorkerId, Is.Null);
        });

        var secondLease = await ClaimRequiredAsync(backend).ConfigureAwait(false);
        Assert.That(await backend.RetryAsync(secondLease, failure, TimeSpan.Zero).ConfigureAwait(false), Is.True);

        var exhausted = await backend.GetAsync(submission.RunId).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(exhausted!.Status, Is.EqualTo(AgentRunStatus.Failed),
                "P3: a run past MaxAttempts must stop retrying.");
            Assert.That(exhausted.FailureCount, Is.EqualTo(2));
            Assert.That(exhausted.FailureCode, Is.EqualTo("handler_failed"));
        });
        Assert.That(await backend.ClaimAsync("worker-2", DefaultLease).ConfigureAwait(false), Is.Null);
    }

    [Test]
    public async Task Retry_makes_a_non_retryable_failure_terminal_immediately()
    {
        var backend = await BackendAsync().ConfigureAwait(false);
        var submission = await backend.SubmitAsync(Request(maxAttempts: 5)).ConfigureAwait(false);
        var lease = await ClaimRequiredAsync(backend).ConfigureAwait(false);

        Assert.That(
            await backend.RetryAsync(lease, new AgentRunFailure("invalid_input", "bad", Retryable: false), TimeSpan.Zero)
                .ConfigureAwait(false),
            Is.True);

        var record = await backend.GetAsync(submission.RunId).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(record!.Status, Is.EqualTo(AgentRunStatus.Failed));
            Assert.That(record.FailureCode, Is.EqualTo("invalid_input"));
            Assert.That(record.FailureCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Reclaimed_expired_lease_counts_against_the_attempt_limit()
    {
        var clock = new ConformanceClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var backend = await BackendAsync(clock: clock).ConfigureAwait(false);
        var submission = await backend.SubmitAsync(Request(maxAttempts: 1)).ConfigureAwait(false);

        await ClaimRequiredAsync(backend, "worker-a", leaseDuration: TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(11));

        Assert.That(await backend.ClaimAsync("worker-b", DefaultLease).ConfigureAwait(false), Is.Null,
            "P3: a crashed worker consumes the attempt it held.");
        var record = await backend.GetAsync(submission.RunId).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(record!.Status, Is.EqualTo(AgentRunStatus.Failed));
            Assert.That(record.FailureCode, Is.EqualTo("lease_expired"));
        });
    }

    [Test]
    public async Task Waiting_run_becomes_claimable_after_resume()
    {
        var backend = await BackendAsync().ConfigureAwait(false);
        var submission = await backend.SubmitAsync(Request()).ConfigureAwait(false);
        var lease = await ClaimRequiredAsync(backend).ConfigureAwait(false);

        Assert.That(
            await backend.WaitForInputAsync(lease, "{\"step\":\"approve\"}", "approval").ConfigureAwait(false),
            Is.True);
        var waiting = await backend.GetAsync(submission.RunId).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(waiting!.Status, Is.EqualTo(AgentRunStatus.WaitingForInput));
            Assert.That(waiting.CheckpointJson, Is.EqualTo("{\"step\":\"approve\"}"));
            Assert.That(waiting.PendingInputDescription, Is.EqualTo("approval"));
            Assert.That(waiting.WorkerId, Is.Null);
            Assert.That(waiting.FencingToken, Is.Null);
        });
        Assert.That(await backend.ClaimAsync("worker-2", DefaultLease).ConfigureAwait(false), Is.Null,
            "A waiting run is not claimable until it is resumed.");

        Assert.That(await backend.ResumeAsync(submission.RunId, "{\"approved\":true}").ConfigureAwait(false), Is.True,
            "P1: resuming a waiting run must succeed.");
        var resumed = await backend.GetAsync(submission.RunId).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(resumed!.Status, Is.EqualTo(AgentRunStatus.Queued));
            Assert.That(resumed.ResumeInputJson, Is.EqualTo("{\"approved\":true}"));
            Assert.That(resumed.PendingInputDescription, Is.Null);
        });

        var resumedLease = await ClaimRequiredAsync(backend, "worker-2").ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(resumedLease.CheckpointJson, Is.EqualTo("{\"step\":\"approve\"}"));
            Assert.That(resumedLease.ResumeInputJson, Is.EqualTo("{\"approved\":true}"));
            Assert.That(resumedLease.Attempt, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task Resume_rejects_runs_that_are_not_waiting_for_input()
    {
        var backend = await BackendAsync().ConfigureAwait(false);
        var submission = await backend.SubmitAsync(Request()).ConfigureAwait(false);

        Assert.That(await backend.ResumeAsync(submission.RunId, "{}").ConfigureAwait(false), Is.False);
        Assert.That(await backend.ResumeAsync("missing-run", "{}").ConfigureAwait(false), Is.False);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Cancellation
    // ---------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Cancel_reaches_every_nonterminal_status()
    {
        var backend = await BackendAsync().ConfigureAwait(false);

        var queued = await backend.SubmitAsync(Request()).ConfigureAwait(false);
        Assert.That(await backend.CancelAsync(queued.RunId).ConfigureAwait(false), Is.True);
        var queuedRecord = await backend.GetAsync(queued.RunId).ConfigureAwait(false);
        Assert.That(queuedRecord!.Status, Is.EqualTo(AgentRunStatus.Cancelled));
        Assert.That(await backend.CancelAsync(queued.RunId).ConfigureAwait(false), Is.False,
            "Cancelling a terminal run reports no change.");

        var waiting = await backend.SubmitAsync(Request()).ConfigureAwait(false);
        var lease = await ClaimRequiredAsync(backend).ConfigureAwait(false);
        Assert.That(await backend.WaitForInputAsync(lease, "{}", "approval").ConfigureAwait(false), Is.True);
        Assert.That(await backend.CancelAsync(waiting.RunId).ConfigureAwait(false), Is.True,
            "P5: a run waiting for input is cancellable.");
        Assert.That((await backend.GetAsync(waiting.RunId).ConfigureAwait(false))!.Status,
            Is.EqualTo(AgentRunStatus.Cancelled));
    }

    [Test]
    public async Task Cancel_of_a_leased_run_is_reported_through_lease_renewal()
    {
        var backend = await BackendAsync().ConfigureAwait(false);
        var submission = await backend.SubmitAsync(Request()).ConfigureAwait(false);
        var lease = await ClaimRequiredAsync(backend).ConfigureAwait(false);

        Assert.That(await backend.CancelAsync(submission.RunId).ConfigureAwait(false), Is.True);

        var requested = await backend.GetAsync(submission.RunId).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            // P4: a leased run is not marked Cancelled behind the worker's back; it observes the request.
            Assert.That(requested!.Status, Is.EqualTo(AgentRunStatus.Leased));
            Assert.That(requested.CancellationRequested, Is.True);
        });

        var renewal = await backend.RenewLeaseAsync(lease, DefaultLease).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(renewal.LeaseIsValid, Is.True);
            Assert.That(renewal.CancellationRequested, Is.True,
                "P4: renewal must report the pending cancellation so the worker can stop.");
        });

        // A cooperative worker acknowledges the cancellation by completing the attempt.
        Assert.That(await backend.CompleteAsync(lease, "{\"late\":true}").ConfigureAwait(false), Is.True);
        Assert.That((await backend.GetAsync(submission.RunId).ConfigureAwait(false))!.Status,
            Is.EqualTo(AgentRunStatus.Cancelled));
    }

    // ---------------------------------------------------------------------------------------------------------
    // Visibility: queue depths, batches, replay
    // ---------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Queue_depths_report_each_status_in_its_own_bucket()
    {
        var backend = await BackendAsync().ConfigureAwait(false);
        var controlPlane = ControlPlane(backend);

        var succeeded = await backend.SubmitAsync(Request(scopeKey: "d1")).ConfigureAwait(false);
        var failed = await backend.SubmitAsync(Request(scopeKey: "d1")).ConfigureAwait(false);
        var waiting = await backend.SubmitAsync(Request(scopeKey: "d1")).ConfigureAwait(false);
        var leased = await backend.SubmitAsync(Request(scopeKey: "d1")).ConfigureAwait(false);
        await backend.SubmitAsync(Request(scopeKey: "d1")).ConfigureAwait(false);

        var lease = await ClaimRequiredAsync(backend).ConfigureAwait(false);
        Assert.That(lease.RunId, Is.EqualTo(succeeded.RunId));
        Assert.That(await backend.CompleteAsync(lease).ConfigureAwait(false), Is.True);

        lease = await ClaimRequiredAsync(backend).ConfigureAwait(false);
        Assert.That(lease.RunId, Is.EqualTo(failed.RunId));
        Assert.That(await backend.FailAsync(lease, new AgentRunFailure("failed", "boom")).ConfigureAwait(false), Is.True);

        lease = await ClaimRequiredAsync(backend).ConfigureAwait(false);
        Assert.That(lease.RunId, Is.EqualTo(waiting.RunId));
        Assert.That(await backend.WaitForInputAsync(lease, "{}", "approval").ConfigureAwait(false), Is.True);

        lease = await ClaimRequiredAsync(backend).ConfigureAwait(false);
        Assert.That(lease.RunId, Is.EqualTo(leased.RunId));

        var depths = await controlPlane.GetQueueDepthsAsync("d1").ConfigureAwait(false);
        Assert.That(depths, Has.Count.EqualTo(1));
        var depth = depths[0];
        Assert.Multiple(() =>
        {
            Assert.That(depth.ScopeKey, Is.EqualTo("d1"));
            Assert.That(depth.QueuedCount, Is.EqualTo(1));
            Assert.That(depth.LeasedCount, Is.EqualTo(1));
            // P8: a succeeded run is not "waiting for input".
            Assert.That(depth.WaitingForInputCount, Is.EqualTo(1));
            Assert.That(depth.FailedCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Batch_catalog_orders_ties_deterministically_and_cancel_covers_every_nonterminal_state()
    {
        var clock = new ConformanceClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var backend = await BackendAsync(clock: clock).ConfigureAwait(false);
        var catalog = BatchCatalog(backend);
        var controller = BatchController(backend);

        // Distinct ticks per submit keep claim order equal to submission order.
        var succeeded = await backend.SubmitAsync(Request(batchId: "b1", caseId: "c1")).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(1));
        var waiting = await backend.SubmitAsync(Request(batchId: "b1", caseId: "c2")).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(1));
        var leased = await backend.SubmitAsync(Request(batchId: "b1", caseId: "c3")).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(1));
        var queued = await backend.SubmitAsync(Request(batchId: "b1", caseId: "c4")).ConfigureAwait(false);

        var lease = await ClaimRequiredAsync(backend).ConfigureAwait(false);
        Assert.That(lease.RunId, Is.EqualTo(succeeded.RunId));
        Assert.That(await backend.CompleteAsync(lease).ConfigureAwait(false), Is.True);

        lease = await ClaimRequiredAsync(backend).ConfigureAwait(false);
        Assert.That(lease.RunId, Is.EqualTo(waiting.RunId));
        Assert.That(await backend.WaitForInputAsync(lease, "{}", "approval").ConfigureAwait(false), Is.True);

        lease = await ClaimRequiredAsync(backend).ConfigureAwait(false);
        Assert.That(lease.RunId, Is.EqualTo(leased.RunId));

        var records = await catalog.GetBatchRunsAsync("b1").ConfigureAwait(false);
        Assert.That(records.Select(r => r.RunId), Is.EqualTo(
            new[] { succeeded.RunId, waiting.RunId, leased.RunId, queued.RunId }),
            "The batch catalog orders by creation time and excludes other batches.");

        // P15: runs created on the same tick must still come back in a stable order.
        var tied = new List<string>();
        for (var i = 0; i < 3; i++)
            tied.Add((await backend.SubmitAsync(Request(batchId: "b2", caseId: $"t{i}")).ConfigureAwait(false)).RunId);
        var tiedRecords = await catalog.GetBatchRunsAsync("b2").ConfigureAwait(false);
        Assert.That(tiedRecords.Select(r => r.RunId),
            Is.EqualTo(tied.OrderBy(id => id, StringComparer.Ordinal)),
            "P15: ties on CreatedAt must order by RunId so batches page deterministically.");

        Assert.That(await controller.CancelBatchAsync("b1").ConfigureAwait(false), Is.EqualTo(3),
            "The succeeded run is already terminal; the other three are not.");

        var succeededRecord = await backend.GetAsync(succeeded.RunId).ConfigureAwait(false);
        var waitingRecord = await backend.GetAsync(waiting.RunId).ConfigureAwait(false);
        var queuedRecord = await backend.GetAsync(queued.RunId).ConfigureAwait(false);
        var leasedRecord = await backend.GetAsync(leased.RunId).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(succeededRecord!.Status, Is.EqualTo(AgentRunStatus.Succeeded));
            Assert.That(waitingRecord!.Status, Is.EqualTo(AgentRunStatus.Cancelled),
                "P5: waiting runs are cancelled by a batch cancel.");
            Assert.That(queuedRecord!.Status, Is.EqualTo(AgentRunStatus.Cancelled));
            Assert.That(leasedRecord!.Status, Is.EqualTo(AgentRunStatus.Leased));
            Assert.That(leasedRecord.CancellationRequested, Is.True);
        });
    }

    /// <summary>B5/D1: a batch identifier belongs to one scope, so batches never cross tenants.</summary>
    [Test]
    public async Task Batch_lookups_and_cancels_are_scoped_to_one_tenant()
    {
        var backend = await BackendAsync().ConfigureAwait(false);
        var catalog = BatchCatalog(backend);
        var controller = BatchController(backend);

        var tenantA = await backend.SubmitAsync(Request(scopeKey: "tenant-a", batchId: "shared-batch")).ConfigureAwait(false);
        var tenantB = await backend.SubmitAsync(Request(scopeKey: "tenant-b", batchId: "shared-batch")).ConfigureAwait(false);

        var all = await catalog.GetBatchRunsAsync("shared-batch").ConfigureAwait(false);
        Assert.That(all.Select(r => r.RunId), Is.EquivalentTo(new[] { tenantA.RunId, tenantB.RunId }),
            "An unscoped lookup sees every run with that batch ID.");

        var onlyB = await catalog.GetBatchRunsAsync("shared-batch", "tenant-b").ConfigureAwait(false);
        Assert.That(onlyB.Select(r => r.RunId), Is.EqualTo(new[] { tenantB.RunId }),
            "A scoped lookup sees only that scope's runs.");

        Assert.That(await controller.CancelBatchAsync("shared-batch", "tenant-b").ConfigureAwait(false), Is.EqualTo(1));

        var recordA = await backend.GetAsync(tenantA.RunId).ConfigureAwait(false);
        var recordB = await backend.GetAsync(tenantB.RunId).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(recordA!.Status, Is.EqualTo(AgentRunStatus.Queued),
                "Tenant a's run must not be cancelled by tenant b's batch cancel.");
            Assert.That(recordB!.Status, Is.EqualTo(AgentRunStatus.Cancelled));
        });
    }

    [Test]
    public async Task Replay_of_a_deadline_exceeded_run_gets_a_usable_deadline()
    {
        var clock = new ConformanceClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var backend = await BackendAsync(clock: clock).ConfigureAwait(false);
        var controlPlane = ControlPlane(backend);

        var submission = await backend.SubmitAsync(Request(deadline: clock.GetUtcNow().AddMinutes(10)))
            .ConfigureAwait(false);
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.That(await backend.ClaimAsync("worker-1", DefaultLease).ConfigureAwait(false), Is.Null);
        Assert.That((await backend.GetAsync(submission.RunId).ConfigureAwait(false))!.Status,
            Is.EqualTo(AgentRunStatus.DeadlineExceeded));

        var replay = await controlPlane.ReplayAsync(submission.RunId).ConfigureAwait(false);
        Assert.That(replay, Is.Not.Null);

        var replayed = await backend.GetAsync(replay!.RunId).ConfigureAwait(false);
        Assert.That(replayed!.Request.Deadline, Is.GreaterThan(clock.GetUtcNow()),
            "B3: a replay must keep the original execution window, not copy an already-expired deadline.");
        Assert.That(await backend.ClaimAsync("worker-1", DefaultLease).ConfigureAwait(false), Is.Not.Null,
            "B3: the replayed run must be claimable.");

        // Replaying twice is idempotent.
        var again = await controlPlane.ReplayAsync(submission.RunId).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(again!.RunId, Is.EqualTo(replay.RunId));
            Assert.That(again.WasDeduplicated, Is.True);
        });
    }
}

/// <summary>Deterministic clock for conformance tests; leases and deadlines never depend on wall time.</summary>
internal sealed class ConformanceClock(DateTimeOffset start) : TimeProvider
{
    private readonly object _sync = new();
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_sync)
            return _now;
    }

    public void Advance(TimeSpan delta)
    {
        lock (_sync)
            _now = _now.Add(delta);
    }
}
