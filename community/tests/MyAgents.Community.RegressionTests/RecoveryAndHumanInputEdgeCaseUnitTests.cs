using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Workflows;
using MyAgents.Runtime.Workers.Sqlite;
using MyAgents.Testing;

namespace MyAgents.Tests;

/// <summary>
/// Positive, negative and edge-case tests for run recovery (lease expiry, retries, fencing, deadlines,
/// wait-for-input and resume) on both run backends, and for workflow pauses for human input and tool approval.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
[NonParallelizable]
public sealed class RecoveryAndHumanInputEdgeCaseUnitTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(10);
    private readonly List<string> _paths = [];

    [TearDown]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        foreach (var p in _paths)
            foreach (var f in new[] { p, p + "-wal", p + "-shm" })
                try { if (File.Exists(f)) File.Delete(f); } catch (IOException) { }
        _paths.Clear();
    }

    private static IEnumerable<TestCaseData> Backends()
    {
        yield return new TestCaseData("memory").SetName("{m}(memory)");
        yield return new TestCaseData("sqlite").SetName("{m}(sqlite)");
    }

    private IAgentRunBackend Backend(string kind, ManualClock clock)
    {
        if (kind == "memory") return new InMemoryAgentRunBackend(clock);
        var p = Path.Combine(Path.GetTempPath(), $"myagents_recovery_{Guid.NewGuid():N}.db");
        _paths.Add(p);
        return new SqliteAgentRunBackend(p, clock);
    }

    private static AgentRunRequest Req(int maxAttempts = 3, DateTimeOffset? deadline = null) =>
        new("handler", "{}", Deadline: deadline, MaxAttempts: maxAttempts);

    // ======================= lease expiry and attempts =======================

    [TestCaseSource(nameof(Backends))]
    public async Task ExpiredLeases_AreRetriedUntilMaxAttempts_ThenFail(string kind)
    {
        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        var sub = await b.SubmitAsync(Req(maxAttempts: 2));

        var first = await b.ClaimAsync("w1", Lease);
        Assert.That(first!.Attempt, Is.EqualTo(1));
        clock.Advance(Lease + TimeSpan.FromSeconds(1));

        var second = await b.ClaimAsync("w2", Lease);
        Assert.That(second, Is.Not.Null, "The expired run was not recovered.");
        Assert.That(second!.Attempt, Is.EqualTo(2));
        Assert.That(second.FailureCount, Is.EqualTo(1));
        clock.Advance(Lease + TimeSpan.FromSeconds(1));

        Assert.That(await b.ClaimAsync("w3", Lease), Is.Null, "A run past MaxAttempts was claimed again.");
        var rec = await b.GetAsync(sub.RunId);
        Assert.That(rec!.Status, Is.EqualTo(AgentRunStatus.Failed));
        Assert.That(rec.FailureCode, Is.EqualTo("lease_expired"));
        Assert.That(rec.WorkerId, Is.Null);
    }

    [TestCaseSource(nameof(Backends))]
    public async Task ExpiredLease_StaleWorkerIsFencedOutOfEveryOperation(string kind)
    {
        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        var sub = await b.SubmitAsync(Req());
        var stale = await b.ClaimAsync("w1", Lease);
        clock.Advance(Lease + TimeSpan.FromSeconds(1));
        var fresh = await b.ClaimAsync("w2", Lease);
        Assert.That(fresh!.FencingToken, Is.GreaterThan(stale!.FencingToken));

        Assert.That((await b.RenewLeaseAsync(stale, Lease)).LeaseIsValid, Is.False);
        Assert.That(await b.SaveCheckpointAsync(stale, "{\"stale\":true}"), Is.False);
        Assert.That(await b.WaitForInputAsync(stale, "{}", "need input"), Is.False);
        Assert.That(await b.RetryAsync(stale, new AgentRunFailure("x", "y"), TimeSpan.Zero), Is.False);
        Assert.That(await b.FailAsync(stale, new AgentRunFailure("x", "y")), Is.False);
        Assert.That(await b.CompleteAsync(stale, "\"stale\""), Is.False);

        var rec = await b.GetAsync(sub.RunId);
        Assert.That(rec!.Status, Is.EqualTo(AgentRunStatus.Leased));
        Assert.That(rec.WorkerId, Is.EqualTo("w2"));
        Assert.That(rec.CheckpointJson, Is.Null);
    }

    [TestCaseSource(nameof(Backends))]
    public async Task RenewedLease_IsNotRecovered_AndExpiresFromTheNewTime(string kind)
    {
        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        await b.SubmitAsync(Req());
        var lease = await b.ClaimAsync("w1", Lease);

        clock.Advance(TimeSpan.FromSeconds(8));
        var renewal = await b.RenewLeaseAsync(lease!, Lease);
        Assert.That(renewal.LeaseIsValid, Is.True);
        Assert.That(renewal.LeaseExpiresAt, Is.EqualTo(T0.AddSeconds(18)));

        clock.Advance(TimeSpan.FromSeconds(5)); // 13s: past the original expiry, inside the renewed one
        Assert.That(await b.ClaimAsync("w2", Lease), Is.Null);
        clock.Advance(TimeSpan.FromSeconds(6)); // 19s
        Assert.That(await b.ClaimAsync("w2", Lease), Is.Not.Null);
    }

    [TestCaseSource(nameof(Backends))]
    public async Task LeaseExpiringExactlyNow_IsRecoverable(string kind)
    {
        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        await b.SubmitAsync(Req());
        await b.ClaimAsync("w1", Lease);
        clock.Advance(Lease);
        Assert.That(await b.ClaimAsync("w2", Lease), Is.Not.Null);
    }

    [TestCaseSource(nameof(Backends))]
    public async Task Checkpoint_SurvivesRecoveryAndIsHandedToTheNextWorker(string kind)
    {
        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        await b.SubmitAsync(Req());
        var first = await b.ClaimAsync("w1", Lease);
        Assert.That(await b.SaveCheckpointAsync(first!, "{\"step\":3}"), Is.True);
        clock.Advance(Lease + TimeSpan.FromSeconds(1));

        var second = await b.ClaimAsync("w2", Lease);
        Assert.That(second!.CheckpointJson, Is.EqualTo("{\"step\":3}"));
    }

    [TestCaseSource(nameof(Backends))]
    public async Task InvalidClaimArguments_AreRejected(string kind)
    {
        var b = Backend(kind, new ManualClock(T0));
        await Assert.ThrowsAsync<ArgumentException>(async () => await b.ClaimAsync(" ", Lease));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await b.ClaimAsync("w", TimeSpan.Zero));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await b.ClaimAsync("w", TimeSpan.FromSeconds(-1)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await b.SubmitAsync(Req(maxAttempts: 0)));
        await Task.CompletedTask;
    }

    [TestCaseSource(nameof(Backends))]
    public async Task RejectedClaimDuration_LeavesRunUnchanged(string kind)
    {
        if (kind == "memory")
            Assert.Ignore("Defect #220: InMemoryAgentRunBackend mutates the run before rejecting the lease duration.");

        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        var sub = await b.SubmitAsync(Req());
        var before = await b.GetAsync(sub.RunId);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await b.ClaimAsync("w1", TimeSpan.MaxValue));

        var after = await b.GetAsync(sub.RunId);
        Assert.That(after, Is.EqualTo(before));
    }

    [TestCaseSource(nameof(Backends))]
    public async Task RejectedClaimDuration_AllowsSubsequentValidClaim(string kind)
    {
        if (kind == "memory")
            Assert.Ignore("Defect #220: InMemoryAgentRunBackend mutates the run before rejecting the lease duration.");

        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        await b.SubmitAsync(Req());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await b.ClaimAsync("w1", TimeSpan.MaxValue));

        var lease = await b.ClaimAsync("w1", Lease);

        Assert.That(lease, Is.Not.Null);
        Assert.That(lease!.WorkerId, Is.EqualTo("w1"));
    }

    [Test]
    [Ignore("Defect #220: InMemoryAgentRunBackend mutates the run before rejecting the lease duration.")]
    public async Task RejectedClaimDuration_WithLeaseLimit_AllowsSubsequentValidClaim()
    {
        var clock = new ManualClock(T0);
        var b = new InMemoryAgentRunBackend(clock, new AgentRunBackendOptions { MaxLeasedRunsPerScope = 1 });
        await b.SubmitAsync(Req() with { ScopeKey = "tenant-a" });
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await b.ClaimAsync("w1", TimeSpan.MaxValue));

        var lease = await b.ClaimAsync("w1", Lease);

        Assert.That(lease, Is.Not.Null);
        Assert.That(lease!.Request.ScopeKey, Is.EqualTo("tenant-a"));
    }

    // ======================= retries =======================

    [TestCaseSource(nameof(Backends))]
    public async Task Retry_WaitsForTheDelay_ThenCountsAgainstMaxAttempts(string kind)
    {
        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        var sub = await b.SubmitAsync(Req(maxAttempts: 2));

        var l1 = await b.ClaimAsync("w", Lease);
        Assert.That(await b.RetryAsync(l1!, new AgentRunFailure("transient", "try again"), TimeSpan.FromSeconds(30)), Is.True);
        var r = await b.GetAsync(sub.RunId);
        Assert.That(r!.Status, Is.EqualTo(AgentRunStatus.RetryScheduled));
        Assert.That(r.NextAttemptAt, Is.EqualTo(T0.AddSeconds(30)));

        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.That(await b.ClaimAsync("w", Lease), Is.Null, "A retry was claimed before its delay elapsed.");
        clock.Advance(TimeSpan.FromSeconds(1));
        var l2 = await b.ClaimAsync("w", Lease);
        Assert.That(l2!.Attempt, Is.EqualTo(2));

        await b.RetryAsync(l2, new AgentRunFailure("transient", "again"), TimeSpan.Zero);
        var final = await b.GetAsync(sub.RunId);
        Assert.That(final!.Status, Is.EqualTo(AgentRunStatus.Failed));
        Assert.That(final.FailureCount, Is.EqualTo(2));
        Assert.That(final.FailureCode, Is.EqualTo("transient"));
    }

    [TestCaseSource(nameof(Backends))]
    public async Task Retry_NonRetryableFailure_FailsImmediately(string kind)
    {
        var b = Backend(kind, new ManualClock(T0));
        var sub = await b.SubmitAsync(Req(maxAttempts: 5));
        var l = await b.ClaimAsync("w", Lease);
        await b.RetryAsync(l!, new AgentRunFailure("fatal", "bad input", Retryable: false), TimeSpan.Zero);
        Assert.That((await b.GetAsync(sub.RunId))!.Status, Is.EqualTo(AgentRunStatus.Failed));
    }

    [TestCaseSource(nameof(Backends))]
    public async Task Retry_NegativeDelay_IsRejected(string kind)
    {
        var b = Backend(kind, new ManualClock(T0));
        await b.SubmitAsync(Req());
        var l = await b.ClaimAsync("w", Lease);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await b.RetryAsync(l!, new AgentRunFailure("x", "y"), TimeSpan.FromSeconds(-1)));
    }

    [TestCaseSource(nameof(Backends))]
    public async Task RejectedRetryDelay_LeavesRunAndLeaseUnchanged(string kind)
    {
        if (kind == "memory")
            Assert.Ignore("Defect #221: InMemoryAgentRunBackend mutates retry state before rejecting the delay.");

        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        var sub = await b.SubmitAsync(Req());
        var lease = await b.ClaimAsync("w", Lease);
        var before = await b.GetAsync(sub.RunId);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await b.RetryAsync(lease!, new AgentRunFailure("transient", "retry"), TimeSpan.MaxValue));

        var after = await b.GetAsync(sub.RunId);
        Assert.That(after, Is.EqualTo(before));
    }

    [TestCaseSource(nameof(Backends))]
    public async Task RejectedRetryDelay_AllowsSubsequentValidRetry(string kind)
    {
        if (kind == "memory")
            Assert.Ignore("Defect #221: InMemoryAgentRunBackend mutates retry state before rejecting the delay.");

        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        var sub = await b.SubmitAsync(Req(maxAttempts: 3));
        var lease = await b.ClaimAsync("w", Lease);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await b.RetryAsync(lease!, new AgentRunFailure("transient", "retry"), TimeSpan.MaxValue));

        var retried = await b.RetryAsync(lease!, new AgentRunFailure("transient", "retry"), TimeSpan.Zero);

        Assert.That(retried, Is.True);
        var rec = await b.GetAsync(sub.RunId);
        Assert.That(rec!.Status, Is.EqualTo(AgentRunStatus.RetryScheduled));
        Assert.That(rec.FailureCount, Is.EqualTo(1));
        Assert.That(rec.WorkerId, Is.Null);
        Assert.That(rec.LeaseId, Is.Null);

        var next = await b.ClaimAsync("w2", Lease);
        Assert.That(next, Is.Not.Null);
        Assert.That(next!.Attempt, Is.EqualTo(2));
    }

    [TestCaseSource(nameof(Backends))]
    public async Task RejectedRetryDelay_AfterValidRetry_PreservesTerminalExhaustion(string kind)
    {
        if (kind == "memory")
            Assert.Ignore("Defect #221: InMemoryAgentRunBackend mutates retry state before rejecting the delay.");

        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        var sub = await b.SubmitAsync(Req(maxAttempts: 2));
        var first = await b.ClaimAsync("w", Lease);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await b.RetryAsync(first!, new AgentRunFailure("transient", "retry"), TimeSpan.MaxValue));
        await b.RetryAsync(first!, new AgentRunFailure("transient", "retry"), TimeSpan.Zero);
        var second = await b.ClaimAsync("w2", Lease);

        var retried = await b.RetryAsync(second!, new AgentRunFailure("transient", "again"), TimeSpan.Zero);

        Assert.That(retried, Is.True);
        var rec = await b.GetAsync(sub.RunId);
        Assert.That(rec!.Status, Is.EqualTo(AgentRunStatus.Failed));
        Assert.That(rec.FailureCount, Is.EqualTo(2));
    }

    // ======================= cancellation and deadlines during recovery =======================

    [TestCaseSource(nameof(Backends))]
    public async Task CancelWhileLeased_ThenLeaseExpires_EndsCancelledNotRetried(string kind)
    {
        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        var sub = await b.SubmitAsync(Req());
        var l = await b.ClaimAsync("w1", Lease);
        Assert.That(await b.CancelAsync(sub.RunId), Is.True);
        Assert.That((await b.RenewLeaseAsync(l!, Lease)).CancellationRequested, Is.True);

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That(await b.ClaimAsync("w2", Lease), Is.Null);
        Assert.That((await b.GetAsync(sub.RunId))!.Status, Is.EqualTo(AgentRunStatus.Cancelled));
        Assert.That(await b.CancelAsync(sub.RunId), Is.False, "A terminal run reported a successful cancel.");
    }

    [TestCaseSource(nameof(Backends))]
    public async Task DeadlinePassedDuringALease_RecoveryEndsDeadlineExceeded(string kind)
    {
        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        var sub = await b.SubmitAsync(Req(deadline: T0.AddSeconds(30)));
        await b.ClaimAsync("w1", Lease);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That(await b.ClaimAsync("w2", Lease), Is.Null);
        Assert.That((await b.GetAsync(sub.RunId))!.Status, Is.EqualTo(AgentRunStatus.DeadlineExceeded));
    }

    [TestCaseSource(nameof(Backends))]
    public async Task Complete_AfterTheDeadline_IsRecordedAsDeadlineExceeded(string kind)
    {
        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        var sub = await b.SubmitAsync(Req(deadline: T0.AddSeconds(5)));
        var l = await b.ClaimAsync("w1", TimeSpan.FromMinutes(5));
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.That(await b.CompleteAsync(l!, "\"late\""), Is.True);
        var rec = await b.GetAsync(sub.RunId);
        Assert.That(rec!.Status, Is.EqualTo(AgentRunStatus.DeadlineExceeded));
        Assert.That(rec.OutputJson, Is.Null);
    }

    // ======================= replay deadline windows =======================

    private static AgentRunRecord ReplayRecord(DateTimeOffset? deadline) =>
        new("run-1", new AgentRunRequest("h", "{}", Deadline: deadline), AgentRunStatus.DeadlineExceeded, 1, 0, T0, T0);

    [TestCase(0)]
    [TestCase(-1)]
    [Ignore("Defect #230: replay accepts a nonpositive source execution window.")]
    public void CreateRequest_RejectsNonpositiveOriginalWindows(long windowTicks)
    {
        var record = ReplayRecord(T0.AddTicks(windowTicks));

        var ex = Assert.Throws<ArgumentException>(
            () => AgentRunReplay.CreateRequest(record, T0.AddMinutes(5)));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain("run-1"));
            Assert.That(ex.Message, Does.Contain("nonpositive execution window"));
        });
    }

    [Test]
    [Ignore("Defect #230: replay surfaces the raw DateTime overflow instead of a validation error.")]
    public void CreateRequest_RejectsUnrepresentableRebasedDeadline()
    {
        var record = ReplayRecord(T0.AddMinutes(10));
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
    public void CreateRequest_PreservesOneTickPositiveWindow()
    {
        var record = ReplayRecord(T0.AddTicks(1));
        var replayAt = T0.AddMinutes(5);

        var replay = AgentRunReplay.CreateRequest(record, replayAt);

        Assert.That(replay.Deadline, Is.EqualTo(replayAt.AddTicks(1)));
    }

    [TestCaseSource(nameof(Backends))]
    [Ignore("Defect #230: replay submits an already-expired run instead of rejecting the source window.")]
    public async Task Replay_NonpositiveSourceWindow_ThrowsWithoutSubmitting(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        var plane = (IAgentRunControlPlane)b;
        var submission = await b.SubmitAsync(
            new AgentRunRequest("h", "{}", ScopeKey: "replay", Deadline: T0), ct);
        Assert.That(await b.ClaimAsync("seed-worker", TimeSpan.FromMinutes(1), ct), Is.Null);
        var source = await b.GetAsync(submission.RunId, ct);
        Assert.That(source!.Status, Is.EqualTo(AgentRunStatus.DeadlineExceeded));
        var before = (await plane.ListRunsAsync(new AgentRunQuery(ScopeKey: "replay"), ct)).Count;

        var single = await Assert.ThrowsAsync<ArgumentException>(
            async () => await plane.ReplayAsync(submission.RunId, ct));
        var afterSingle = (await plane.ListRunsAsync(new AgentRunQuery(ScopeKey: "replay"), ct)).Count;
        var batch = await Assert.ThrowsAsync<ArgumentException>(
            async () => await plane.ReplayBatchAsync(new AgentRunQuery(ScopeKey: "replay"), ct));
        var afterBatch = (await plane.ListRunsAsync(new AgentRunQuery(ScopeKey: "replay"), ct)).Count;

        Assert.Multiple(() =>
        {
            Assert.That(single!.Message, Does.Contain("nonpositive execution window"));
            Assert.That(batch!.Message, Is.EqualTo(single.Message));
            Assert.That(afterSingle, Is.EqualTo(before));
            Assert.That(afterBatch, Is.EqualTo(before));
        });
    }

    // ======================= wait for input and resume =======================

    [TestCaseSource(nameof(Backends))]
    public async Task WaitForInput_ReleasesTheLease_ThenResumeRequeuesWithTheInput(string kind)
    {
        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        var sub = await b.SubmitAsync(Req());
        var l = await b.ClaimAsync("w1", Lease);
        Assert.That(await b.WaitForInputAsync(l!, "{\"paused\":1}", "Approve the refund?"), Is.True);

        var waiting = await b.GetAsync(sub.RunId);
        Assert.That(waiting!.Status, Is.EqualTo(AgentRunStatus.WaitingForInput));
        Assert.That(waiting.PendingInputDescription, Is.EqualTo("Approve the refund?"));
        Assert.That(waiting.WorkerId, Is.Null);
        Assert.That(await b.ClaimAsync("w2", Lease), Is.Null, "A waiting run was claimed before it was resumed.");

        clock.Advance(TimeSpan.FromHours(1)); // waiting runs have no lease to expire
        Assert.That((await b.GetAsync(sub.RunId))!.Status, Is.EqualTo(AgentRunStatus.WaitingForInput));
        Assert.That(await b.CompleteAsync(l!, "{}"), Is.False, "The released lease could still complete the run.");

        Assert.That(await b.ResumeAsync(sub.RunId, "{\"approved\":true}"), Is.True);
        Assert.That(await b.ResumeAsync(sub.RunId, "{\"approved\":false}"), Is.False, "A second resume overwrote the first.");

        var resumed = await b.ClaimAsync("w2", Lease);
        Assert.That(resumed!.ResumeInputJson, Is.EqualTo("{\"approved\":true}"));
        Assert.That(resumed.CheckpointJson, Is.EqualTo("{\"paused\":1}"));
        Assert.That(resumed.FencingToken, Is.GreaterThan(l!.FencingToken));
        Assert.That(await b.CompleteAsync(resumed, "\"ok\""), Is.True);
    }

    [TestCaseSource(nameof(Backends))]
    public async Task Resume_OfARunThatIsNotWaiting_ReturnsFalse(string kind)
    {
        var b = Backend(kind, new ManualClock(T0));
        var sub = await b.SubmitAsync(Req());
        Assert.That(await b.ResumeAsync(sub.RunId, "{}"), Is.False);
        Assert.That(await b.ResumeAsync("no-such-run", "{}"), Is.False);
        await Assert.ThrowsAsync<ArgumentException>(async () => await b.ResumeAsync(" ", "{}"));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await b.ResumeAsync(sub.RunId, null!));
    }

    [TestCaseSource(nameof(Backends))]
    public async Task WaitForInput_RequiresADescription(string kind)
    {
        var b = Backend(kind, new ManualClock(T0));
        await b.SubmitAsync(Req());
        var l = await b.ClaimAsync("w", Lease);
        await Assert.ThrowsAsync<ArgumentException>(async () => await b.WaitForInputAsync(l!, "{}", " "));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await b.WaitForInputAsync(l!, null!, "d"));
    }

    [TestCaseSource(nameof(Backends))]
    public async Task WaitingRun_CanBeCancelled_AndThenNotResumed(string kind)
    {
        var b = Backend(kind, new ManualClock(T0));
        var sub = await b.SubmitAsync(Req());
        var l = await b.ClaimAsync("w", Lease);
        await b.WaitForInputAsync(l!, "{}", "need input");
        Assert.That(await b.CancelAsync(sub.RunId), Is.True);
        Assert.That((await b.GetAsync(sub.RunId))!.Status, Is.EqualTo(AgentRunStatus.Cancelled));
        Assert.That(await b.ResumeAsync(sub.RunId, "{}"), Is.False);
    }

    [TestCaseSource(nameof(Backends))]
    public async Task WaitingRun_PastItsDeadline_CannotBeResumed(string kind)
    {
        var clock = new ManualClock(T0);
        var b = Backend(kind, clock);
        var sub = await b.SubmitAsync(Req(deadline: T0.AddMinutes(5)));
        var l = await b.ClaimAsync("w", Lease);
        await b.WaitForInputAsync(l!, "{}", "need input");
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.That(await b.ResumeAsync(sub.RunId, "{}"), Is.False);
        Assert.That((await b.GetAsync(sub.RunId))!.Status, Is.EqualTo(AgentRunStatus.DeadlineExceeded));
    }

    [Test]
    public async Task Sqlite_RecoveryWorksAcrossBackendInstances_WithWaitingRuns()
    {
        var clock = new ManualClock(T0);
        var p = Path.Combine(Path.GetTempPath(), $"myagents_recovery_{Guid.NewGuid():N}.db");
        _paths.Add(p);
        var first = new SqliteAgentRunBackend(p, clock);
        var sub = await first.SubmitAsync(Req());
        var l = await first.ClaimAsync("w1", Lease);
        await first.WaitForInputAsync(l!, "{\"cp\":1}", "approve?");

        var restarted = new SqliteAgentRunBackend(p, clock);
        Assert.That((await restarted.GetAsync(sub.RunId))!.PendingInputDescription, Is.EqualTo("approve?"));
        Assert.That(await restarted.ResumeAsync(sub.RunId, "\"yes\""), Is.True);
        var again = new SqliteAgentRunBackend(p, clock);
        Assert.That((await again.ClaimAsync("w2", Lease))!.ResumeInputJson, Is.EqualTo("\"yes\""));
    }

    [Test]
    public async Task Sqlite_ExpireWaitingRuns_OnlyExpiresOverdueWaitingRuns()
    {
        var clock = new ManualClock(T0);
        var p = Path.Combine(Path.GetTempPath(), $"myagents_recovery_{Guid.NewGuid():N}.db");
        _paths.Add(p);
        var b = new SqliteAgentRunBackend(p, clock);
        var overdue = await b.SubmitAsync(Req(deadline: T0.AddMinutes(1)));
        var open = await b.SubmitAsync(Req());
        var l1 = await b.ClaimAsync("w", Lease);
        await b.WaitForInputAsync(l1!, "{}", "a");
        var l2 = await b.ClaimAsync("w", Lease);
        await b.WaitForInputAsync(l2!, "{}", "b");

        Assert.That(await b.ExpireWaitingRunsAsync(T0.AddMinutes(2)), Is.EqualTo(1));
        var ids = new[] { (await b.GetAsync(overdue.RunId))!.Status, (await b.GetAsync(open.RunId))!.Status };
        Assert.That(ids, Is.EquivalentTo(new[] { AgentRunStatus.DeadlineExceeded, AgentRunStatus.WaitingForInput }));
        Assert.That(await b.ExpireWaitingRunsAsync(T0.AddMinutes(2)), Is.Zero);
    }

    // ======================= workflow human input =======================

    public sealed record Steps(List<string> Answers, string Phase);

    /// <summary>Workflow driven by a delegate, so each test states its own behaviour.</summary>
    private sealed class LambdaWorkflow<T>(string id, int version, Func<IWorkflowSession<T>, CancellationToken, ValueTask> run) : IWorkflow<T>
    {
        public string Id => id;
        public int StateVersion => version;
        public ValueTask RunAsync(IWorkflowSession<T> session, CancellationToken cancellationToken = default) => run(session, cancellationToken);
    }

    private static WorkflowHost Host() =>
        new(AgentTestKit.CreateSessionFactory(new ScriptedChatClient(_ => "agent reply"), new ServiceCollection().BuildServiceProvider()));

    /// <summary>Asks two questions in turn, keeping each answer in state.</summary>
    private static LambdaWorkflow<Steps> TwoQuestions(int version = 1) => new("two-questions", version, async (s, ct) =>
    {
        var pending = s.GetPendingHumanInput();
        if (pending?.Reply is { } reply)
            s.State = s.State with { Answers = [.. s.State.Answers, $"{pending.StepId}={reply}"] };

        if (s.State.Answers.Count == 0)
            await WorkflowSteps.RequestHumanInputAsync(s, "q1", "First question?", ct);
        if (s.State.Answers.Count == 1)
            await WorkflowSteps.RequestHumanInputAsync(s, "q2", "Second question?", ct);
        s.State = s.State with { Phase = "done" };
    });

    [Test]
    public async Task HumanInput_TwoPausesInARow_EachResumeCarriesItsReply()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var host = Host();
        var wf = TwoQuestions();

        var p1 = await Assert.ThrowsAsync<HumanInputRequiredException>(async () => await host.RunAsync(wf, new Steps([], "start"), ct));
        Assert.That(p1!.Snapshot.PendingHumanInput!.StepId, Is.EqualTo("q1"));
        Assert.That(p1.Message, Does.Contain("q1"));

        var p2 = await Assert.ThrowsAsync<HumanInputRequiredException>(async () => await host.ResumeWithInputAsync(wf, p1.Snapshot, "A", cancellationToken: ct));
        Assert.That(p2!.Snapshot.PendingHumanInput!.StepId, Is.EqualTo("q2"));
        Assert.That(p2.Snapshot.PendingHumanInput.Reply, Is.Null, "The new pause carries the previous reply.");
        Assert.That(p2.Snapshot.SessionId, Is.EqualTo(p1.Snapshot.SessionId));

        var final = await host.ResumeWithInputAsync(wf, p2.Snapshot, "B", cancellationToken: ct);
        Assert.That(final.Answers, Is.EqualTo(new[] { "q1=A", "q2=B" }));
        Assert.That(final.Phase, Is.EqualTo("done"));
    }

    [Test]
    public async Task HumanInput_SnapshotSurvivesJsonPersistence()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var host = Host();
        var wf = TwoQuestions();
        var paused = await Assert.ThrowsAsync<HumanInputRequiredException>(async () => await host.RunAsync(wf, new Steps([], "start"), ct));

        var json = JsonSerializer.Serialize(paused!.Snapshot);
        var restored = JsonSerializer.Deserialize<WorkflowSnapshot>(json)!;
        Assert.That(restored, Is.EqualTo(paused.Snapshot));

        var p2 = await Assert.ThrowsAsync<HumanInputRequiredException>(async () => await host.ResumeWithInputAsync(wf, restored, "A", cancellationToken: ct));
        Assert.That(p2!.Snapshot.PendingHumanInput!.StepId, Is.EqualTo("q2"));
    }

    [Test]
    public async Task HumanInput_ResumingTheSameSnapshotTwice_IsDeterministic()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var host = Host();
        var wf = new LambdaWorkflow<Steps>("once", 1, async (s, c) =>
        {
            if (s.GetPendingHumanInput()?.Reply is { } r) { s.State = s.State with { Phase = r }; return; }
            await WorkflowSteps.RequestHumanInputAsync(s, "q", "Q?", c);
        });
        var paused = await Assert.ThrowsAsync<HumanInputRequiredException>(async () => await host.RunAsync(wf, new Steps([], "start"), ct));
        Assert.That((await host.ResumeWithInputAsync(wf, paused!.Snapshot, "first", cancellationToken: ct)).Phase, Is.EqualTo("first"));
        Assert.That((await host.ResumeWithInputAsync(wf, paused.Snapshot, "second", cancellationToken: ct)).Phase, Is.EqualTo("second"));
        Assert.That(paused.Snapshot.PendingHumanInput!.Reply, Is.Null, "Resuming mutated the caller's snapshot.");
    }

    [Test]
    public async Task HumanInput_InvalidRequestsAndResumes_AreRejected()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var host = Host();
        var wf = TwoQuestions();
        var paused = await Assert.ThrowsAsync<HumanInputRequiredException>(async () => await host.RunAsync(wf, new Steps([], "start"), ct));

        await Assert.ThrowsAsync<ArgumentException>(async () => await host.ResumeWithInputAsync(wf, paused!.Snapshot, " ", cancellationToken: ct));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await host.ResumeWithInputAsync(wf, null!, "x", cancellationToken: ct));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await host.ResumeWithInputAsync<Steps>(null!, paused!.Snapshot, "x", cancellationToken: ct));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await host.ResumeWithInputAsync(wf, paused!.Snapshot with { PendingHumanInput = null }, "x", cancellationToken: ct));

        var other = new LambdaWorkflow<Steps>("other-id", 1, (_, _) => ValueTask.CompletedTask);
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.ResumeWithInputAsync(other, paused!.Snapshot, "x", cancellationToken: ct));

        var badStep = new LambdaWorkflow<Steps>("bad", 1, async (s, c) => await WorkflowSteps.RequestHumanInputAsync(s, " ", "prompt", c));
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.RunAsync(badStep, new Steps([], ""), ct));
        var badPrompt = new LambdaWorkflow<Steps>("bad", 1, async (s, c) => await WorkflowSteps.RequestHumanInputAsync(s, "step", "", c));
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.RunAsync(badPrompt, new Steps([], ""), ct));
    }

    [Test]
    public async Task HumanInput_CancelledTokenWins_OverThePause()
    {
        var host = Host();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var wf = new LambdaWorkflow<Steps>("c", 1, async (s, c) => await WorkflowSteps.RequestHumanInputAsync(s, "q", "Q?", c));
        await Assert.CatchAsync<OperationCanceledException>(async () => await host.RunAsync(wf, new Steps([], ""), cts.Token));
        await Task.CompletedTask;
    }

    [Test]
    public async Task Resume_NullState_IsRejected()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var host = Host();
        var wf = TwoQuestions();
        var snap = new WorkflowSnapshot("two-questions", 1, "s", "null");
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.ResumeAsync(wf, snap, cancellationToken: ct));
        await Assert.CatchAsync<JsonException>(async () => await host.ResumeAsync(wf, snap with { StateJson = "{not json" }, cancellationToken: ct));
    }

    [Test]
    public async Task Resume_SnapshotFromADifferentStateVersion_IsRejected()
    {
        // The snapshot records the state schema version it was written with. Resuming a version-1 snapshot
        // with a workflow whose state is now version 2 should not silently deserialize the old shape.
        var ct = TestContext.CurrentContext.CancellationToken;
        var host = Host();
        var paused = await Assert.ThrowsAsync<HumanInputRequiredException>(async () =>
            await host.RunAsync(TwoQuestions(version: 1), new Steps([], "start"), ct));
        var atQ2 = await Assert.ThrowsAsync<HumanInputRequiredException>(async () =>
            await host.ResumeWithInputAsync(TwoQuestions(version: 1), paused!.Snapshot, "A", cancellationToken: ct));
        Assert.That(atQ2!.Snapshot.StateVersion, Is.EqualTo(1));

        // Resuming at q2 would complete the workflow, so any exception here can only come from a version check.
        await Assert.CatchAsync(async () => await host.ResumeWithInputAsync(TwoQuestions(version: 2), atQ2.Snapshot, "B", cancellationToken: ct),
            "A snapshot written with state version 1 was resumed by a version-2 workflow without any check.");
    }

    [Test]
    public async Task ToolApproval_PauseAndResume_DeliversTheDecision()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var host = Host();
        var wf = ApprovalThenQuestion();

        var paused = await Assert.ThrowsAsync<HumanInputRequiredException>(async () => await host.RunAsync(wf, new Steps([], "start"), ct));
        Assert.That(paused!.Snapshot.PendingToolApproval!.ApprovalId, Is.EqualTo("ap-1"));
        Assert.That(paused.Message, Does.Contain("tool approval"));
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.ResumeWithInputAsync(wf, paused.Snapshot, "x", cancellationToken: ct));

        var next = await Assert.ThrowsAsync<HumanInputRequiredException>(async () =>
            await host.ResumeWithToolApprovalAsync(wf, paused.Snapshot, new ToolApprovalDecision(ToolApprovalStatus.Approved, T0, "alice"), cancellationToken: ct));
        Assert.That(next!.Snapshot.PendingHumanInput!.StepId, Is.EqualTo("after-approval"));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await host.ResumeWithToolApprovalAsync(wf, paused.Snapshot, null!, cancellationToken: ct));
    }

    [Test]
    public async Task ToolApproval_ADecidedApproval_IsNotCarriedIntoTheNextPause()
    {
        // After the approval is decided, the workflow pauses again for ordinary human input. That pause
        // should describe the human-input step, not the old (already decided) tool approval.
        var ct = TestContext.CurrentContext.CancellationToken;
        var host = Host();
        var wf = ApprovalThenQuestion();
        var paused = await Assert.ThrowsAsync<HumanInputRequiredException>(async () => await host.RunAsync(wf, new Steps([], "start"), ct));
        var next = await Assert.ThrowsAsync<HumanInputRequiredException>(async () =>
            await host.ResumeWithToolApprovalAsync(wf, paused!.Snapshot, new ToolApprovalDecision(ToolApprovalStatus.Approved, T0), cancellationToken: ct));

        Assert.That(next!.Snapshot.PendingToolApproval, Is.Null, "The decided tool approval was copied into the next pause.");
        Assert.That(next.Message, Does.Contain("after-approval"));
    }

    private static LambdaWorkflow<Steps> ApprovalThenQuestion() => new("approve-then-ask", 1, async (s, ct) =>
    {
        var approval = ((IWorkflowApprovalContext)s).GetPendingToolApproval();
        if (approval?.Decision.Status == ToolApprovalStatus.Approved)
        {
            if (s.GetPendingHumanInput()?.Reply is { } r) { s.State = s.State with { Phase = r }; return; }
            await WorkflowSteps.RequestHumanInputAsync(s, "after-approval", "Anything else?", ct);
        }

        var request = new ToolApprovalRequest("ap-1", s.SessionId, "delete_file", "{}", T0);
        await WorkflowSteps.RequestToolApprovalAsync(s, new PendingToolApproval("ap-1", request,
            new ToolApprovalDecision(ToolApprovalStatus.Pending, T0)), ct);
    });

    // ======================= workflow step helpers =======================

    [Test]
    public async Task Steps_EmptyAgentListsAreRejected_AndUnknownAgentsNamed()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var host = Host();
        host.RegisterAgent("Writer", new AgentDefinition("writer", [], "w", []));
        string? error = null;
        var wf = new LambdaWorkflow<Steps>("steps", 1, async (s, c) =>
        {
            await Assert.ThrowsAsync<ArgumentException>(async () => await WorkflowSteps.RunSequentialAsync(s, [], AgentTestKit.UserMessage("x"), c));
            await Assert.ThrowsAsync<ArgumentException>(async () => await WorkflowSteps.RunConcurrentAsync(s, [], AgentTestKit.UserMessage("x"), c));
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await s.CallAgentAsync("nobody", AgentTestKit.UserMessage("x"), c));
            error = ex!.Message;
            var ok = await s.CallAgentAsync("WRITER", AgentTestKit.UserMessage("x"), c);
            s.State = s.State with { Phase = AgentTestKit.AssistantText(ok) };
        });
        var final = await host.RunAsync(wf, new Steps([], ""), ct);
        Assert.That(final.Phase, Is.EqualTo("agent reply"), "Agent names should resolve case-insensitively.");
        Assert.That(error, Does.Contain("nobody").And.Contain("Writer"));
    }

    [TestCase(1, 1)]
    [TestCase(3, 3)]
    public async Task Handoff_StopsAtMaxHops(int maxHops, int expectedCalls)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => "hop");
        var host = new WorkflowHost(AgentTestKit.CreateSessionFactory(chat, new ServiceCollection().BuildServiceProvider()));
        host.RegisterAgent("a", new AgentDefinition("a", [], "a", []));
        var wf = new LambdaWorkflow<Steps>("handoff", 1, async (s, c) =>
            await WorkflowSteps.RunHandoffAsync(s, "a", AgentTestKit.UserMessage("go"), (_, _) => "a", maxHops: maxHops, cancellationToken: c));
        await host.RunAsync(wf, new Steps([], ""), ct);
        Assert.That(chat.Calls, Is.EqualTo(expectedCalls));
    }

    [TestCase(0)]
    [TestCase(-1)]
    [Ignore("Defect #222: nonpositive handoff caps must be rejected before dispatch.")]
    public async Task Handoff_RejectsNonPositiveMaxHopsBeforeDispatch(int maxHops)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var selectorCalls = 0;
        var chat = new ScriptedChatClient(_ => "hop");
        var host = new WorkflowHost(AgentTestKit.CreateSessionFactory(chat, new ServiceCollection().BuildServiceProvider()));
        host.RegisterAgent("a", new AgentDefinition("a", [], "a", []));
        var wf = new LambdaWorkflow<Steps>("handoff", 1, async (s, c) =>
            await WorkflowSteps.RunHandoffAsync(s, "a", AgentTestKit.UserMessage("go"), (_, _) =>
            {
                selectorCalls++;
                return "a";
            }, maxHops: maxHops, cancellationToken: c));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await host.RunAsync(wf, new Steps([], ""), ct));
        Assert.That(chat.Calls, Is.Zero);
        Assert.That(selectorCalls, Is.Zero);
    }

    [Test]
    [Ignore("Defect #222: the next-speaker selector runs after the final permitted hop.")]
    public async Task Handoff_DoesNotSelectNextAgentAfterFinalHop()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var selectorCalls = 0;
        var chat = new ScriptedChatClient(_ => "hop");
        var host = new WorkflowHost(AgentTestKit.CreateSessionFactory(chat, new ServiceCollection().BuildServiceProvider()));
        host.RegisterAgent("a", new AgentDefinition("a", [], "a", []));
        var wf = new LambdaWorkflow<Steps>("handoff", 1, async (s, c) =>
            await WorkflowSteps.RunHandoffAsync(s, "a", AgentTestKit.UserMessage("go"), (_, _) =>
            {
                selectorCalls++;
                return "a";
            }, maxHops: 1, cancellationToken: c));

        await host.RunAsync(wf, new Steps([], ""), ct);

        Assert.That(chat.Calls, Is.EqualTo(1));
        Assert.That(selectorCalls, Is.Zero);
    }

    [Test]
    [Ignore("Defect #222: a final-hop selector exception replaces a successful result.")]
    public async Task Handoff_FinalHopSelectorExceptionDoesNotReplaceResult()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        AgentTurnResult? turn = null;
        var chat = new ScriptedChatClient(_ => "hop");
        var host = new WorkflowHost(AgentTestKit.CreateSessionFactory(chat, new ServiceCollection().BuildServiceProvider()));
        host.RegisterAgent("a", new AgentDefinition("a", [], "a", []));
        var wf = new LambdaWorkflow<Steps>("handoff", 1, async (s, c) =>
            turn = await WorkflowSteps.RunHandoffAsync(s, "a", AgentTestKit.UserMessage("go"),
                (_, _) => throw new InvalidOperationException("selector must not run"),
                maxHops: 1, cancellationToken: c));

        await host.RunAsync(wf, new Steps([], ""), ct);

        Assert.That(turn, Is.Not.Null);
        Assert.That(AgentTestKit.AssistantText(turn!), Is.EqualTo("hop"));
    }

    [Test]
    public async Task Handoff_TerminationConditionStopsEarly()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var n = 0;
        var chat = new ScriptedChatClient(_ => ++n == 2 ? "DONE" : "more");
        var host = new WorkflowHost(AgentTestKit.CreateSessionFactory(chat, new ServiceCollection().BuildServiceProvider()));
        host.RegisterAgent("a", new AgentDefinition("a", [], "a", []));
        var wf = new LambdaWorkflow<Steps>("handoff", 1, async (s, c) =>
            await WorkflowSteps.RunHandoffAsync(s, "a", AgentTestKit.UserMessage("go"), (_, _) => "a",
                termination: new TextMentionTermination("DONE"), maxHops: 10, cancellationToken: c));
        await host.RunAsync(wf, new Steps([], ""), ct);
        Assert.That(chat.Calls, Is.EqualTo(2));
    }

    [Test]
    [Ignore("Defect #223: handoff does not reset stateful termination between independent runs.")]
    public async Task TerminationIsolation_Handoff_RepeatedRunsStartFresh()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedToolCallClient(_ => ScriptedToolCallClient.TextWithUsage("hop", 60));
        var host = new WorkflowHost(AgentTestKit.CreateSessionFactory(chat, new ServiceCollection().BuildServiceProvider()));
        host.RegisterAgent("a", new AgentDefinition("a", [], "a", []));
        var termination = new TokenBudgetTermination(100);
        var wf = new LambdaWorkflow<Steps>("handoff", 1, async (s, c) =>
            await WorkflowSteps.RunHandoffAsync(s, "a", AgentTestKit.UserMessage("go"), (_, _) => "a",
                termination: termination, maxHops: 10, cancellationToken: c));

        var beforeFirst = chat.Calls;
        await host.RunAsync(wf, new Steps([], ""), ct);
        var firstRunCalls = chat.Calls - beforeFirst;

        var beforeSecond = chat.Calls;
        await host.RunAsync(wf, new Steps([], ""), ct);
        var secondRunCalls = chat.Calls - beforeSecond;

        Assert.That(firstRunCalls, Is.EqualTo(2));
        Assert.That(secondRunCalls, Is.EqualTo(2));
    }

    [Test]
    public async Task TerminationIsolation_AgentLoop_RepeatedRunsStartFresh()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedToolCallClient(_ => ScriptedToolCallClient.TextWithUsage("hop", 60));
        using var session = AgentTestKit.CreateSession(chat, "termination-isolation", []);
        var termination = new TokenBudgetTermination(100);

        var first = await AgentLoop.RunAsync(session, AgentTestKit.UserMessage("go"), termination, maxTurns: 10, cancellationToken: ct);
        var second = await AgentLoop.RunAsync(session, AgentTestKit.UserMessage("go"), termination, maxTurns: 10, cancellationToken: ct);

        Assert.That(first.TurnsCompleted, Is.EqualTo(2));
        Assert.That(second.TurnsCompleted, Is.EqualTo(2));
    }

    [Test]
    public void Host_Registration_ValidatesArguments()
    {
        Assert.Throws<ArgumentNullException>(() => _ = new WorkflowHost(null!));
        var host = Host();
        Assert.Throws<ArgumentException>(() => host.RegisterAgent(" ", new AgentDefinition("a", [], "a", [])));
        Assert.Throws<ArgumentNullException>(() => host.RegisterAgent("a", null!));
    }

    [Test]
    public void HumanInputRequiredException_NullSnapshot_ThrowsArgumentNull()
    {
        Assert.Throws<ArgumentNullException>(() => _ = new HumanInputRequiredException(null!));
    }
}
