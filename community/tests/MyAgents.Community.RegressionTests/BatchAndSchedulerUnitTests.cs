using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using MyAgents.Runtime.Workers.Sqlite;
using MyAgents.Testing;

namespace MyAgents.Tests;

/// <summary>
/// Batch fan-out and fan-in (<see cref="AgentBatchCoordinator"/>, <see cref="AgentRunBatchSubmitter"/>,
/// <see cref="AgentRunBatchReporter"/>, <see cref="AgentRunBatchController"/>) and the durable scheduler
/// (<see cref="AgentRunSchedulerService"/>): due-time firing, missed-occurrence policies, idempotent submission and the
/// hosted polling loop. Time is driven by <see cref="ManualClock"/>.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
[NonParallelizable]
public sealed class BatchAndSchedulerUnitTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-03T08:00:00Z");

    private static AgentRunRequest Request(string input = "{}", string handler = "worker") => new(handler, input);

    private static string TempPath(string name) =>
        Path.Combine(Path.GetTempPath(), $"myagents_{name}_{Guid.NewGuid():N}.db");

    private static void TryDelete(string path)
    {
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

    /// <summary>Claims and returns every run that is ready now, in claim order.</summary>
    private static async Task<List<AgentRunLease>> DrainAsync(IAgentRunBackend backend, CancellationToken ct)
    {
        var leases = new List<AgentRunLease>();
        while (await backend.ClaimAsync("drain", TimeSpan.FromMinutes(5), ct) is { } lease)
            leases.Add(lease);
        return leases;
    }

    // ================================================================ Fan-out

    [Test]
    public async Task FanOut_SubmitsEveryRequestUnderTheBatchId_InOrder()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend(new ManualClock(Start));

        var ids = await AgentBatchCoordinator.FanOutAsync(
            backend, "batch-1", [Request("""{"n":1}"""), Request("""{"n":2}"""), Request("""{"n":3}""")], ct);

        Assert.That(ids, Has.Count.EqualTo(3));
        Assert.That(ids, Is.Unique);
        var runs = await backend.GetBatchRunsAsync("batch-1", ct);
        Assert.Multiple(() =>
        {
            Assert.That(runs.Select(r => r.RunId), Is.EquivalentTo(ids));
            Assert.That(runs.All(r => r.Request.BatchId == "batch-1"), Is.True);
            Assert.That(runs.All(r => r.Status == AgentRunStatus.Queued), Is.True);
        });
    }

    [Test]
    public async Task FanOut_OfNoRequests_SubmitsNothing()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();

        var ids = await AgentBatchCoordinator.FanOutAsync(backend, "empty", [], ct);

        Assert.That(ids, Is.Empty);
        Assert.That(await backend.GetBatchRunsAsync("empty", ct), Is.Empty);
    }

    [Test]
    public async Task FanOut_OverridesABatchIdAlreadyOnTheRequest()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();

        await AgentBatchCoordinator.FanOutAsync(backend, "right", [Request() with { BatchId = "wrong" }], ct);

        Assert.That(await backend.GetBatchRunsAsync("right", ct), Has.Count.EqualTo(1));
        Assert.That(await backend.GetBatchRunsAsync("wrong", ct), Is.Empty);
    }

    [Test]
    public async Task FanOut_RejectsMissingArguments()
    {
        var backend = new InMemoryAgentRunBackend();
        await Assert.ThatAsync(async () => await AgentBatchCoordinator.FanOutAsync(null!, "b", []), Throws.ArgumentNullException);
        await Assert.ThatAsync(async () => await AgentBatchCoordinator.FanOutAsync(backend, " ", []), Throws.ArgumentException);
        await Assert.ThatAsync(async () => await AgentBatchCoordinator.FanOutAsync(backend, "b", null!), Throws.ArgumentNullException);
    }

    // ================================================================ Fan-in

    /// <summary>A parent run that is waiting for its children, and its child run ids.</summary>
    private static async Task<(string ParentId, IReadOnlyList<string> ChildIds)> ParentWaitingForChildren(
        InMemoryAgentRunBackend backend, int children, CancellationToken ct)
    {
        var parent = await backend.SubmitAsync(Request(handler: "parent"), ct);
        var parentLease = await backend.ClaimAsync("w", TimeSpan.FromMinutes(5), ct);
        Assert.That(parentLease!.RunId, Is.EqualTo(parent.RunId));
        Assert.That(await backend.WaitForInputAsync(parentLease, "{}", "waiting for children", ct), Is.True);

        var requests = Enumerable.Range(0, children).Select(i => Request($$"""{"child":{{i}}}""", "child")).ToList();
        var ids = await AgentBatchCoordinator.FanOutAsync(backend, "fan", requests, ct);
        return (parent.RunId, ids);
    }

    [Test]
    public async Task FanIn_WhenEveryChildIsTerminal_ResumesTheParentWithTheChildRecords()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();
        var (parentId, childIds) = await ParentWaitingForChildren(backend, 2, ct);
        var leases = await DrainAsync(backend, ct);
        Assert.That(await backend.CompleteAsync(leases[0], """{"ok":1}""", ct), Is.True);
        Assert.That(await backend.FailAsync(leases[1], new AgentRunFailure("boom", "child failed", Retryable: false), ct), Is.True);

        var resumed = await AgentBatchCoordinator.TryFanInAsync(
            backend, parentId, childIds, AgentTestKit.JsonInfo<IReadOnlyList<AgentRunRecord>>(), ct);

        var parent = await backend.GetAsync(parentId, ct);
        Assert.That(resumed, Is.True);
        Assert.That(parent!.Status, Is.EqualTo(AgentRunStatus.Queued), "The parent must be queued again to continue.");
        using var payload = JsonDocument.Parse(parent.ResumeInputJson!);
        var statuses = payload.RootElement.EnumerateArray()
            .Select(e => e.GetProperty("Status").ToString())
            .ToList();
        Assert.That(payload.RootElement.GetArrayLength(), Is.EqualTo(2));
        TestContext.Out.WriteLine($"Child statuses in the fan-in payload: {string.Join(", ", statuses)}");
    }

    [Test]
    public async Task FanIn_WhileAChildIsStillRunning_DoesNotResumeTheParent()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();
        var (parentId, childIds) = await ParentWaitingForChildren(backend, 2, ct);
        var first = await backend.ClaimAsync("w", TimeSpan.FromMinutes(5), ct);
        await backend.CompleteAsync(first!, "{}", ct);
        // The second child is still queued.

        var resumed = await AgentBatchCoordinator.TryFanInAsync(
            backend, parentId, childIds, AgentTestKit.JsonInfo<IReadOnlyList<AgentRunRecord>>(), ct);

        Assert.That(resumed, Is.False);
        Assert.That((await backend.GetAsync(parentId, ct))!.Status, Is.EqualTo(AgentRunStatus.WaitingForInput));
    }

    [Test]
    [Ignore("Defect #229: fan-in treats a retry-scheduled child as terminal and resumes the parent.")]
    public async Task FanIn_WithRetryScheduledChild_DoesNotResumeParent()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();
        var (parentId, childIds) = await ParentWaitingForChildren(backend, 1, ct);
        var lease = await backend.ClaimAsync("w", TimeSpan.FromMinutes(5), ct);
        Assert.That(lease, Is.Not.Null);
        Assert.That(
            await backend.RetryAsync(
                lease!,
                new AgentRunFailure("transient", "retry later", Retryable: true),
                TimeSpan.FromMinutes(5),
                ct),
            Is.True);
        Assert.That((await backend.GetAsync(childIds[0], ct))!.Status, Is.EqualTo(AgentRunStatus.RetryScheduled));

        var resumed = await AgentBatchCoordinator.TryFanInAsync(
            backend, parentId, childIds, AgentTestKit.JsonInfo<IReadOnlyList<AgentRunRecord>>(), ct);
        var parent = await backend.GetAsync(parentId, ct);

        Assert.Multiple(() =>
        {
            Assert.That(resumed, Is.False);
            Assert.That(parent!.Status, Is.EqualTo(AgentRunStatus.WaitingForInput));
            Assert.That(parent.ResumeInputJson, Is.Null);
        });
    }

    [Test]
    [Ignore("Defect #229: fan-in resumes the parent before a retry-scheduled child completes.")]
    public async Task FanIn_AfterRetryScheduledChildCompletes_ResumesParent()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();
        var (parentId, childIds) = await ParentWaitingForChildren(backend, 2, ct);
        var completed = await backend.ClaimAsync("w", TimeSpan.FromMinutes(5), ct);
        var retried = await backend.ClaimAsync("w", TimeSpan.FromMinutes(5), ct);
        Assert.That(completed, Is.Not.Null);
        Assert.That(retried, Is.Not.Null);
        Assert.That(await backend.CompleteAsync(completed!, """{"ok":1}""", ct), Is.True);
        Assert.That(
            await backend.RetryAsync(
                retried!,
                new AgentRunFailure("transient", "retry now", Retryable: true),
                TimeSpan.Zero,
                ct),
            Is.True);
        Assert.That((await backend.GetAsync(retried.RunId, ct))!.Status, Is.EqualTo(AgentRunStatus.RetryScheduled));

        var before = await AgentBatchCoordinator.TryFanInAsync(
            backend, parentId, childIds, AgentTestKit.JsonInfo<IReadOnlyList<AgentRunRecord>>(), ct);
        Assert.That(before, Is.False);

        var retryLease = await backend.ClaimAsync("w", TimeSpan.FromMinutes(5), ct);
        Assert.That(retryLease, Is.Not.Null);
        Assert.That(retryLease!.RunId, Is.EqualTo(retried.RunId));
        Assert.That(await backend.CompleteAsync(retryLease, """{"ok":2}""", ct), Is.True);

        var after = await AgentBatchCoordinator.TryFanInAsync(
            backend, parentId, childIds, AgentTestKit.JsonInfo<IReadOnlyList<AgentRunRecord>>(), ct);
        var parent = await backend.GetAsync(parentId, ct);

        Assert.That(after, Is.True);
        Assert.That(parent!.Status, Is.EqualTo(AgentRunStatus.Queued));
        var resumedChildren = JsonSerializer.Deserialize(
            parent.ResumeInputJson!,
            AgentTestKit.JsonInfo<IReadOnlyList<AgentRunRecord>>());
        Assert.That(resumedChildren, Has.Count.EqualTo(2));
        Assert.That(resumedChildren!.Select(child => child.Status), Is.All.EqualTo(AgentRunStatus.Succeeded));
    }

    [TestCase(AgentRunStatus.Leased)]
    [TestCase(AgentRunStatus.WaitingForInput)]
    public async Task FanIn_WithLeasedOrWaitingChild_DoesNotResumeParent(AgentRunStatus status)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();
        var (parentId, childIds) = await ParentWaitingForChildren(backend, 1, ct);
        var lease = await backend.ClaimAsync("w", TimeSpan.FromMinutes(5), ct);
        Assert.That(lease, Is.Not.Null);
        if (status == AgentRunStatus.WaitingForInput)
            Assert.That(await backend.WaitForInputAsync(lease!, "{}", "need input", ct), Is.True);
        Assert.That((await backend.GetAsync(childIds[0], ct))!.Status, Is.EqualTo(status));

        var resumed = await AgentBatchCoordinator.TryFanInAsync(
            backend, parentId, childIds, AgentTestKit.JsonInfo<IReadOnlyList<AgentRunRecord>>(), ct);
        var parent = await backend.GetAsync(parentId, ct);

        Assert.Multiple(() =>
        {
            Assert.That(resumed, Is.False);
            Assert.That(parent!.Status, Is.EqualTo(AgentRunStatus.WaitingForInput));
            Assert.That(parent.ResumeInputJson, Is.Null);
        });
    }

    [Test]
    public async Task FanIn_WithDeadlineExceededChild_ResumesParent()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();
        var (parentId, _) = await ParentWaitingForChildren(backend, 0, ct);
        var child = await backend.SubmitAsync(
            Request(handler: "child") with { Deadline = DateTimeOffset.UtcNow.AddMinutes(-1) }, ct);
        Assert.That(await backend.ClaimAsync("w", TimeSpan.FromMinutes(5), ct), Is.Null);
        Assert.That((await backend.GetAsync(child.RunId, ct))!.Status, Is.EqualTo(AgentRunStatus.DeadlineExceeded));

        var resumed = await AgentBatchCoordinator.TryFanInAsync(
            backend, parentId, [child.RunId], AgentTestKit.JsonInfo<IReadOnlyList<AgentRunRecord>>(), ct);
        var parent = await backend.GetAsync(parentId, ct);

        Assert.That(resumed, Is.True);
        Assert.That(parent!.Status, Is.EqualTo(AgentRunStatus.Queued));
        var resumedChildren = JsonSerializer.Deserialize(
            parent.ResumeInputJson!,
            AgentTestKit.JsonInfo<IReadOnlyList<AgentRunRecord>>());
        Assert.That(resumedChildren!.Select(record => record.Status), Is.EqualTo(new[] { AgentRunStatus.DeadlineExceeded }));
    }

    [Test]
    public async Task FanIn_WithACancelledChild_CountsItAsFinished()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();
        var (parentId, childIds) = await ParentWaitingForChildren(backend, 2, ct);
        await backend.CancelAsync(childIds[0], ct);
        await backend.CancelAsync(childIds[1], ct);

        var resumed = await AgentBatchCoordinator.TryFanInAsync(
            backend, parentId, childIds, AgentTestKit.JsonInfo<IReadOnlyList<AgentRunRecord>>(), ct);

        Assert.That(resumed, Is.True);
    }

    [Test]
    public async Task FanIn_OfNoChildren_OrAnUnknownChild_DoesNotResume()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();
        var (parentId, _) = await ParentWaitingForChildren(backend, 0, ct);
        var info = AgentTestKit.JsonInfo<IReadOnlyList<AgentRunRecord>>();

        var none = await AgentBatchCoordinator.TryFanInAsync(backend, parentId, [], info, ct);
        var unknown = await AgentBatchCoordinator.TryFanInAsync(backend, parentId, ["no-such-run"], info, ct);
        Assert.That((none, unknown), Is.EqualTo((false, false)));
        Assert.That((await backend.GetAsync(parentId, ct))!.Status, Is.EqualTo(AgentRunStatus.WaitingForInput));
    }

    [Test]
    public async Task FanIn_ToAParentThatIsNotWaiting_ReturnsFalse()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();
        var parent = await backend.SubmitAsync(Request(handler: "parent"), ct);
        var children = await AgentBatchCoordinator.FanOutAsync(backend, "fan", [Request()], ct);
        foreach (var lease in await DrainAsync(backend, ct))
        {
            if (lease.RunId != parent.RunId)
                await backend.CompleteAsync(lease, "{}", ct);
        }

        var resumed = await AgentBatchCoordinator.TryFanInAsync(
            backend, parent.RunId, children, AgentTestKit.JsonInfo<IReadOnlyList<AgentRunRecord>>(), ct);

        Assert.That(resumed, Is.False);
    }

    // ================================================================ Batch submitter

    private static async IAsyncEnumerable<AgentRunBatchCase> Cases(params AgentRunBatchCase[] cases)
    {
        foreach (var c in cases)
        {
            await Task.Yield();
            yield return c;
        }
    }

    [Test]
    public async Task Submitter_StampsBatchAndCaseIds_AndYieldsOneSubmissionPerCase()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();
        var submitter = new AgentRunBatchSubmitter(backend);

        var submissions = new List<AgentRunSubmission>();
        await foreach (var s in submitter.SubmitAsync("eval-1", Cases(new AgentRunBatchCase("case-a", Request()), new AgentRunBatchCase("case-b", Request())), ct))
            submissions.Add(s);

        var runs = await backend.GetBatchRunsAsync("eval-1", ct);
        Assert.Multiple(() =>
        {
            Assert.That(submissions, Has.Count.EqualTo(2));
            Assert.That(runs.Select(r => r.Request.CaseId), Is.EquivalentTo(new[] { "case-a", "case-b" }));
        });
    }

    [Test]
    public async Task Submitter_ResubmittingAnIdempotentCase_IsDeduplicated()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();
        var submitter = new AgentRunBatchSubmitter(backend);
        var batchCase = new AgentRunBatchCase("case-a", Request() with { IdempotencyKey = "case-a-key" });

        var first = new List<AgentRunSubmission>();
        await foreach (var s in submitter.SubmitAsync("eval-1", Cases(batchCase), ct))
            first.Add(s);
        var second = new List<AgentRunSubmission>();
        await foreach (var s in submitter.SubmitAsync("eval-1", Cases(batchCase), ct))
            second.Add(s);

        Assert.Multiple(() =>
        {
            Assert.That(second.Single().WasDeduplicated, Is.True);
            Assert.That(second.Single().RunId, Is.EqualTo(first.Single().RunId));
        });
    }

    [Test]
    public async Task Submitter_RejectsACaseWithABlankId()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var submitter = new AgentRunBatchSubmitter(new InMemoryAgentRunBackend());

        await Assert.ThatAsync(async () =>
        {
            await foreach (var _ in submitter.SubmitAsync("eval-1", Cases(new AgentRunBatchCase(" ", Request())), ct))
            {
            }
        }, Throws.ArgumentException);
        Assert.Throws<ArgumentNullException>(() => _ = new AgentRunBatchSubmitter(null!));
    }

    // ================================================================ Reporter and controller

    [Test]
    public async Task Reporter_CountsEachOutcome_AndReportsCompletionAndSuccessRate()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();
        var ids = await AgentBatchCoordinator.FanOutAsync(backend, "b", [Request(), Request(), Request(), Request()], ct);
        var leases = await DrainAsync(backend, ct);
        await backend.CompleteAsync(leases[0], "{}", ct);
        await backend.CompleteAsync(leases[1], "{}", ct);
        await backend.FailAsync(leases[2], new AgentRunFailure("x", "failed", Retryable: false), ct);
        // The fourth stays leased, so the batch is not complete.

        var summary = await new AgentRunBatchReporter(backend).GetSummaryAsync("b", ct);

        Assert.Multiple(() =>
        {
            Assert.That(summary.RunCount, Is.EqualTo(4));
            Assert.That(summary.SucceededCount, Is.EqualTo(2));
            Assert.That(summary.FailedCount, Is.EqualTo(1));
            Assert.That(summary.PendingCount, Is.EqualTo(1));
            Assert.That(summary.IsComplete, Is.False);
            Assert.That(summary.SuccessRate, Is.EqualTo(0.5));
            Assert.That(summary.TraceSummaries, Is.Null, "No trace sink was given.");
        });

        await backend.CompleteAsync(leases[3], "{}", ct);
        var done = await new AgentRunBatchReporter(backend).GetSummaryAsync("b", ct);
        Assert.That(done.IsComplete, Is.True);
        Assert.That(done.SuccessRate, Is.EqualTo(0.75));
    }

    [Test]
    public async Task Reporter_ForAnUnknownBatch_ReportsAnEmptyCompleteBatchWithNoSuccessRate()
    {
        var ct = TestContext.CurrentContext.CancellationToken;

        var summary = await new AgentRunBatchReporter(new InMemoryAgentRunBackend()).GetSummaryAsync("nothing", ct);

        Assert.Multiple(() =>
        {
            Assert.That(summary.RunCount, Is.Zero);
            Assert.That(summary.IsComplete, Is.True);
            Assert.That(summary.SuccessRate, Is.Null);
        });
    }

    [Test]
    public async Task Reporter_RejectsABlankBatchIdAndANullCatalog()
    {
        await Assert.ThatAsync(
            async () => await new AgentRunBatchReporter(new InMemoryAgentRunBackend()).GetSummaryAsync(" "),
            Throws.ArgumentException);
        Assert.Throws<ArgumentNullException>(() => _ = new AgentRunBatchReporter(null!));
    }

    [Test]
    public async Task Controller_CancelsQueuedRuns_FlagsLeasedRuns_AndLeavesFinishedRunsAlone()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var backend = new InMemoryAgentRunBackend();
        var ids = await AgentBatchCoordinator.FanOutAsync(backend, "b", [Request(), Request(), Request()], ct);
        var finished = await backend.ClaimAsync("w", TimeSpan.FromMinutes(5), ct);
        await backend.CompleteAsync(finished!, "{}", ct);
        var leased = await backend.ClaimAsync("w", TimeSpan.FromMinutes(5), ct);
        var other = await AgentBatchCoordinator.FanOutAsync(backend, "other", [Request()], ct);

        var affected = await new AgentRunBatchController(backend).CancelAsync("b", ct);

        var leasedRecord = await backend.GetAsync(leased!.RunId, ct);
        var queuedId = ids.Single(id => id != finished!.RunId && id != leased.RunId);
        var queued = await backend.GetAsync(queuedId, ct);
        var done = await backend.GetAsync(finished!.RunId, ct);
        var untouched = await backend.GetAsync(other[0], ct);
        Assert.Multiple(() =>
        {
            Assert.That(affected, Is.EqualTo(2), "One queued and one leased run are affected.");
            Assert.That(queued!.Status, Is.EqualTo(AgentRunStatus.Cancelled));
            Assert.That(leasedRecord!.CancellationRequested, Is.True);
            Assert.That(done!.Status, Is.EqualTo(AgentRunStatus.Succeeded));
            Assert.That(untouched!.Status, Is.EqualTo(AgentRunStatus.Queued), "Another batch was touched.");
        });

        Assert.That(await new AgentRunBatchController(backend).CancelAsync("b", ct), Is.EqualTo(1),
            "Only the still-leased run remains non-terminal.");
    }

    [Test]
    public async Task Controller_RejectsABlankBatchId()
    {
        await Assert.ThatAsync(
            async () => await new AgentRunBatchController(new InMemoryAgentRunBackend()).CancelAsync(""),
            Throws.ArgumentException);
        Assert.Throws<ArgumentNullException>(() => _ = new AgentRunBatchController(null!));
    }

    [Test]
    public async Task Batch_OnSqlite_FanOutReportAndCancelWorkTheSameWay()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("batch");
        try
        {
            var backend = new SqliteAgentRunBackend(path);
            await AgentBatchCoordinator.FanOutAsync(backend, "b", [Request(), Request()], ct);
            var lease = await backend.ClaimAsync("w", TimeSpan.FromMinutes(5), ct);
            await backend.CompleteAsync(lease!, "{}", ct);

            var cancelled = await new AgentRunBatchController(backend).CancelAsync("b", ct);
            var summary = await new AgentRunBatchReporter(backend).GetSummaryAsync("b", ct);

            Assert.Multiple(() =>
            {
                Assert.That(cancelled, Is.EqualTo(1));
                Assert.That(summary.RunCount, Is.EqualTo(2));
                Assert.That(summary.SucceededCount, Is.EqualTo(1));
                Assert.That(summary.CancelledCount, Is.EqualTo(1));
                Assert.That(summary.IsComplete, Is.True);
            });
        }
        finally
        {
            TryDelete(path);
        }
    }

    // ================================================================ Scheduler

    private sealed class SchedulerHarness : IDisposable
    {
        public SchedulerHarness(AgentRunSchedulerOptions? options = null)
        {
            Path = TempPath("scheduler");
            Clock = new ManualClock(Start);
            Store = new SqliteAgentScheduleStore(Path, Clock);
            Backend = new InMemoryAgentRunBackend(Clock);
            Service = new AgentRunSchedulerService(
                Store,
                Backend,
                Options.Create(options ?? new AgentRunSchedulerOptions()),
                NullLogger<AgentRunSchedulerService>.Instance,
                Clock);
        }

        public string Path { get; }

        public ManualClock Clock { get; }

        public SqliteAgentScheduleStore Store { get; }

        public InMemoryAgentRunBackend Backend { get; }

        public AgentRunSchedulerService Service { get; }

        public void Dispose()
        {
            Service.Dispose();
            TryDelete(Path);
        }
    }

    private static AgentScheduleDefinition Daily(MissedOccurrencePolicy policy = MissedOccurrencePolicy.Skip) =>
        new("daily", "0 9 * * *", "report", """{"kind":"daily"}""", ScopeKey: "team-a", MaxAttempts: 2, MissedPolicy: policy);

    [Test]
    public async Task Tick_BeforeTheScheduleIsDue_SubmitsNothing()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness();
        await h.Store.UpsertAsync(Daily(), ct);

        Assert.That(await h.Service.TickAsync(ct), Is.Zero);
        Assert.That(await DrainAsync(h.Backend, ct), Is.Empty);
    }

    [Test]
    public async Task Tick_WhenDue_SubmitsARunFromTheDefinition_AndAdvancesTheSchedule()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness();
        await h.Store.UpsertAsync(Daily(), ct);
        h.Clock.Set(DateTimeOffset.Parse("2026-11-03T09:00:10Z"));

        var submitted = await h.Service.TickAsync(ct);

        var run = (await DrainAsync(h.Backend, ct)).Single().Request;
        var record = await h.Store.GetAsync("daily", ct);
        Assert.Multiple(() =>
        {
            Assert.That(submitted, Is.EqualTo(1));
            Assert.That(run.HandlerId, Is.EqualTo("report"));
            Assert.That(run.InputJson, Is.EqualTo("""{"kind":"daily"}"""));
            Assert.That(run.ScopeKey, Is.EqualTo("team-a"));
            Assert.That(run.MaxAttempts, Is.EqualTo(2));
            Assert.That(run.IdempotencyKey, Is.EqualTo("schedule:daily:20261103T0900Z"));
            Assert.That(record!.NextRunAtUtc, Is.EqualTo(DateTimeOffset.Parse("2026-11-04T09:00:00Z")));
            Assert.That(record.LastTriggeredAtUtc, Is.EqualTo(DateTimeOffset.Parse("2026-11-03T09:00:00Z")));
        });
    }

    [Test]
    public async Task Tick_TwiceAtTheSameTime_SubmitsOnlyOnce()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness();
        await h.Store.UpsertAsync(Daily(), ct);
        h.Clock.Set(DateTimeOffset.Parse("2026-11-03T09:00:10Z"));

        var first = await h.Service.TickAsync(ct);
        var second = await h.Service.TickAsync(ct);

        Assert.That((first, second), Is.EqualTo((1, 0)));
        Assert.That(await DrainAsync(h.Backend, ct), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Tick_WhenTheOccurrenceWasAlreadySubmitted_IsDeduplicated_ButStillAdvances()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness();
        await h.Store.UpsertAsync(Daily(), ct);
        h.Clock.Set(DateTimeOffset.Parse("2026-11-03T09:00:10Z"));
        // Another scheduler node already submitted this occurrence.
        var key = AgentRunSchedulerService.CreateOccurrenceIdempotencyKey("daily", DateTimeOffset.Parse("2026-11-03T09:00:00Z"));
        await h.Backend.SubmitAsync(new AgentRunRequest("report", """{"kind":"daily"}""", key, "team-a", MaxAttempts: 2), ct);

        var submitted = await h.Service.TickAsync(ct);

        Assert.That(submitted, Is.Zero, "A deduplicated submission is not counted.");
        Assert.That(await DrainAsync(h.Backend, ct), Has.Count.EqualTo(1));
        Assert.That((await h.Store.GetAsync("daily", ct))!.NextRunAtUtc, Is.EqualTo(DateTimeOffset.Parse("2026-11-04T09:00:00Z")));
    }

    [Test]
    public async Task Tick_SkipsAPausedSchedule_AndAfterResumeFiresFromTheNextFutureOccurrence()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness();
        await h.Store.UpsertAsync(Daily(), ct);
        await h.Store.PauseAsync("daily", ct);
        h.Clock.Set(DateTimeOffset.Parse("2026-11-03T09:00:10Z"));

        Assert.That(await h.Service.TickAsync(ct), Is.Zero, "A paused schedule fired.");

        // Documented: resume recomputes the next future occurrence, so the one missed while paused is dropped.
        await h.Store.ResumeAsync("daily", ct);
        Assert.That(await h.Service.TickAsync(ct), Is.Zero, "The occurrence missed while paused was fired after resume.");
        Assert.That((await h.Store.GetAsync("daily", ct))!.NextRunAtUtc, Is.EqualTo(DateTimeOffset.Parse("2026-11-04T09:00:00Z")));

        h.Clock.Set(DateTimeOffset.Parse("2026-11-04T09:00:10Z"));
        Assert.That(await h.Service.TickAsync(ct), Is.EqualTo(1));
    }

    [Test]
    public async Task Skip_FiresAnOccurrenceThatIsLateButInsideTheGraceWindow()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness(new AgentRunSchedulerOptions { GraceWindow = TimeSpan.FromMinutes(5) });
        await h.Store.UpsertAsync(Daily(MissedOccurrencePolicy.Skip), ct);
        h.Clock.Set(DateTimeOffset.Parse("2026-11-03T09:05:00Z"));

        Assert.That(await h.Service.TickAsync(ct), Is.EqualTo(1), "Exactly at the edge of the grace window still fires.");
    }

    [Test]
    public async Task Skip_DropsAnOccurrenceOutsideTheGraceWindow_AndMovesToTheNextFutureOne()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness(new AgentRunSchedulerOptions { GraceWindow = TimeSpan.FromMinutes(1) });
        await h.Store.UpsertAsync(Daily(MissedOccurrencePolicy.Skip), ct);
        h.Clock.Set(DateTimeOffset.Parse("2026-11-06T10:00:00Z"));

        var submitted = await h.Service.TickAsync(ct);

        Assert.That(submitted, Is.Zero);
        Assert.That((await h.Store.GetAsync("daily", ct))!.NextRunAtUtc, Is.EqualTo(DateTimeOffset.Parse("2026-11-07T09:00:00Z")));
    }

    [Test]
    [Ignore("Defect #225: a skipped first occurrence is recorded as triggered.")]
    public async Task Skip_FirstOccurrenceOutsideGrace_LeavesLastTriggeredNull()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness(new AgentRunSchedulerOptions { GraceWindow = TimeSpan.FromMinutes(1) });
        await h.Store.UpsertAsync(Daily(MissedOccurrencePolicy.Skip), ct);
        h.Clock.Set(DateTimeOffset.Parse("2026-11-06T10:00:00Z"));

        var submitted = await h.Service.TickAsync(ct);
        var record = await h.Store.GetAsync("daily", ct);

        Assert.Multiple(() =>
        {
            Assert.That(submitted, Is.Zero);
            Assert.That(record!.NextRunAtUtc, Is.EqualTo(DateTimeOffset.Parse("2026-11-07T09:00:00Z")));
            Assert.That(record.LastTriggeredAtUtc, Is.Null);
        });
    }

    [Test]
    public async Task Skip_AfterGenuineTrigger_PreservesLastTriggered()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness(new AgentRunSchedulerOptions { GraceWindow = TimeSpan.FromMinutes(1) });
        await h.Store.UpsertAsync(Daily(MissedOccurrencePolicy.Skip), ct);
        h.Clock.Set(DateTimeOffset.Parse("2026-11-03T09:00:10Z"));
        Assert.That(await h.Service.TickAsync(ct), Is.EqualTo(1));
        var fired = await h.Store.GetAsync("daily", ct);
        Assert.That(fired!.LastTriggeredAtUtc, Is.EqualTo(DateTimeOffset.Parse("2026-11-03T09:00:00Z")));

        h.Clock.Set(DateTimeOffset.Parse("2026-11-06T10:00:00Z"));
        Assert.That(await h.Service.TickAsync(ct), Is.Zero);
        var skipped = await h.Store.GetAsync("daily", ct);

        Assert.Multiple(() =>
        {
            Assert.That(skipped!.NextRunAtUtc, Is.EqualTo(DateTimeOffset.Parse("2026-11-07T09:00:00Z")));
            Assert.That(skipped.LastTriggeredAtUtc, Is.EqualTo(DateTimeOffset.Parse("2026-11-03T09:00:00Z")));
        });
    }

    [Test]
    [Ignore("Defect #225: SQLite persists the MinValue sentinel instead of NULL.")]
    public async Task SqliteScheduleStore_MinValueSentinel_PersistsNullLastTriggered()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("schedule-null");
        try
        {
            var store = new SqliteAgentScheduleStore(path, new ManualClock(Start));
            var created = await store.UpsertAsync(
                new AgentScheduleDefinition("advance-nullable", "0 * * * *", "handler", "{}"), ct);
            var firstNext = created.NextRunAtUtc.AddHours(1);

            var advanced = await store.TryAdvanceAsync(
                "advance-nullable", created.NextRunAtUtc, firstNext, DateTimeOffset.MinValue, ct);
            var record = await store.GetAsync("advance-nullable", ct);

            Assert.Multiple(() =>
            {
                Assert.That(advanced, Is.True);
                Assert.That(record!.NextRunAtUtc, Is.EqualTo(firstNext));
                Assert.That(record.LastTriggeredAtUtc, Is.Null);
            });
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Test]
    public async Task CatchUpOne_FiresOnlyTheLatestMissedOccurrence()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness();
        await h.Store.UpsertAsync(Daily(MissedOccurrencePolicy.CatchUpOne), ct);
        h.Clock.Set(DateTimeOffset.Parse("2026-11-06T10:00:00Z"));

        var submitted = await h.Service.TickAsync(ct);

        var run = (await DrainAsync(h.Backend, ct)).Single().Request;
        var next = (await h.Store.GetAsync("daily", ct))!.NextRunAtUtc;
        Assert.Multiple(() =>
        {
            Assert.That(submitted, Is.EqualTo(1));
            Assert.That(run.IdempotencyKey, Is.EqualTo("schedule:daily:20261106T0900Z"));
            Assert.That(next, Is.EqualTo(DateTimeOffset.Parse("2026-11-07T09:00:00Z")));
        });
    }

    [Test]
    public async Task CatchUpAll_FiresEveryMissedOccurrence()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness();
        await h.Store.UpsertAsync(Daily(MissedOccurrencePolicy.CatchUpAll), ct);
        h.Clock.Set(DateTimeOffset.Parse("2026-11-06T10:00:00Z"));

        var submitted = await h.Service.TickAsync(ct);

        var keys = (await DrainAsync(h.Backend, ct)).Select(l => l.Request.IdempotencyKey).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(submitted, Is.EqualTo(4));
            Assert.That(keys, Is.EquivalentTo(new[]
            {
                "schedule:daily:20261103T0900Z",
                "schedule:daily:20261104T0900Z",
                "schedule:daily:20261105T0900Z",
                "schedule:daily:20261106T0900Z",
            }));
        });
    }

    [Test]
    public async Task CatchUpAll_IsCappedPerTick_AndTheRestFireOnTheNextTick()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness(new AgentRunSchedulerOptions { MaxCatchUpOccurrences = 2 });
        await h.Store.UpsertAsync(Daily(MissedOccurrencePolicy.CatchUpAll), ct);
        h.Clock.Set(DateTimeOffset.Parse("2026-11-06T10:00:00Z"));

        var first = await h.Service.TickAsync(ct);
        var afterFirst = (await h.Store.GetAsync("daily", ct))!.NextRunAtUtc;
        var second = await h.Service.TickAsync(ct);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(2));
            Assert.That(afterFirst, Is.EqualTo(DateTimeOffset.Parse("2026-11-05T09:00:00Z")));
            Assert.That(second, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task Tick_WithNoSchedules_SubmitsNothing()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness();
        h.Clock.Set(DateTimeOffset.Parse("2030-01-01T00:00:00Z"));

        Assert.That(await h.Service.TickAsync(ct), Is.Zero);
    }

    [Test]
    public void OccurrenceKey_IsMinutePrecisionUtc_AndRejectsABlankId()
    {
        var local = new DateTimeOffset(2026, 11, 3, 4, 0, 59, TimeSpan.FromHours(-5));

        Assert.Multiple(() =>
        {
            Assert.That(AgentRunSchedulerService.CreateOccurrenceIdempotencyKey("s", local), Is.EqualTo("schedule:s:20261103T0900Z"));
            Assert.Throws<ArgumentException>(() => AgentRunSchedulerService.CreateOccurrenceIdempotencyKey(" ", local));
        });
    }

    private static void AssertOccurrenceKeyForCulture(string cultureName)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            var occurrence = new DateTimeOffset(2026, 6, 1, 10, 15, 0, TimeSpan.Zero);

            Assert.That(
                AgentRunSchedulerService.CreateOccurrenceIdempotencyKey("sync-job", occurrence),
                Is.EqualTo("schedule:sync-job:20260601T1015Z"));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [TestCase("en-US")]
    [TestCase("ja-JP")]
    public void OccurrenceKey_IsCultureInvariant_ForGregorianCultures(string cultureName) =>
        AssertOccurrenceKeyForCulture(cultureName);

    [TestCase("th-TH")]
    [TestCase("ar-SA")]
    [Ignore("Defect #224: occurrence keys use the process culture's calendar.")]
    public void OccurrenceKey_IsCultureInvariant_ForNonGregorianCultures(string cultureName) =>
        AssertOccurrenceKeyForCulture(cultureName);

    [Test]
    public void OccurrenceKey_NormalizesOffsets_AndDistinguishesOccurrences()
    {
        var utc = new DateTimeOffset(2026, 6, 1, 10, 15, 0, TimeSpan.Zero);
        var equivalentOffset = new DateTimeOffset(2026, 6, 1, 15, 45, 0, TimeSpan.FromHours(5.5));
        var nextMinute = utc.AddMinutes(1);

        var utcKey = AgentRunSchedulerService.CreateOccurrenceIdempotencyKey("sync-job", utc);

        Assert.Multiple(() =>
        {
            Assert.That(
                AgentRunSchedulerService.CreateOccurrenceIdempotencyKey("sync-job", equivalentOffset),
                Is.EqualTo(utcKey));
            Assert.That(
                AgentRunSchedulerService.CreateOccurrenceIdempotencyKey("sync-job", nextMinute),
                Is.Not.EqualTo(utcKey));
        });
    }

    [Test]
    public void SchedulerOptions_Validation_RejectsOutOfRangeValues()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(new AgentRunSchedulerOptions { PollInterval = TimeSpan.Zero }.Validate);
            Assert.Throws<ArgumentOutOfRangeException>(new AgentRunSchedulerOptions { GraceWindow = TimeSpan.FromSeconds(-1) }.Validate);
            Assert.Throws<ArgumentOutOfRangeException>(new AgentRunSchedulerOptions { MaxCatchUpOccurrences = 0 }.Validate);
            Assert.DoesNotThrow(new AgentRunSchedulerOptions { GraceWindow = TimeSpan.Zero, MaxCatchUpOccurrences = 1 }.Validate);
        });
    }

    [Test]
    public void SchedulerService_ValidatesItsOptionsAndDependencies()
    {
        var path = TempPath("scheduler-ctor");
        try
        {
            var store = new SqliteAgentScheduleStore(path, new ManualClock(Start));
            var backend = new InMemoryAgentRunBackend();
            var logger = NullLogger<AgentRunSchedulerService>.Instance;
            var good = Options.Create(new AgentRunSchedulerOptions());
            Assert.Multiple(() =>
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => _ = new AgentRunSchedulerService(
                    store, backend, Options.Create(new AgentRunSchedulerOptions { PollInterval = TimeSpan.Zero }), logger));
                Assert.Throws<ArgumentNullException>(() => _ = new AgentRunSchedulerService(null!, backend, good, logger));
                Assert.Throws<ArgumentNullException>(() => _ = new AgentRunSchedulerService(store, null!, good, logger));
                Assert.Throws<ArgumentNullException>(() => _ = new AgentRunSchedulerService(store, backend, good, null!));
            });
        }
        finally
        {
            TryDelete(path);
        }
    }

    // ================================================================ Hosted loop

    [Test]
    public async Task HostedLoop_PollsAndSubmitsADueRun_OnceAcrossManyTicks()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness(new AgentRunSchedulerOptions { PollInterval = TimeSpan.FromMilliseconds(25) });
        await h.Store.UpsertAsync(Daily(), ct);
        h.Clock.Set(DateTimeOffset.Parse("2026-11-03T09:00:10Z"));

        await h.Service.StartAsync(ct);
        AgentScheduleRecord? fired = null;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (fired is null && DateTime.UtcNow < deadline)
        {
            var record = await h.Store.GetAsync("daily", ct);
            if (record!.LastTriggeredAtUtc is not null)
                fired = record;
            else
                await Task.Delay(25, ct);
        }
        await Task.Delay(300, ct); // let several more polls happen
        await h.Service.StopAsync(ct);

        Assert.That(fired, Is.Not.Null, "The hosted loop never submitted the due run.");
        Assert.That(await DrainAsync(h.Backend, ct), Has.Count.EqualTo(1), "Repeated polls must not submit the run again.");
    }

    /// <summary>A schedule store whose first <c>failures</c> due-lists throw, then behaves normally.</summary>
    private sealed class FlakyScheduleStore(IAgentScheduleStore inner, int failures) : IAgentScheduleStore
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ValueTask<IReadOnlyList<AgentScheduleRecord>> ListDueAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _calls) <= failures
                ? ValueTask.FromException<IReadOnlyList<AgentScheduleRecord>>(new InvalidOperationException("store offline"))
                : inner.ListDueAsync(nowUtc, cancellationToken);

        public ValueTask<AgentScheduleRecord> UpsertAsync(AgentScheduleDefinition definition, CancellationToken cancellationToken = default) => inner.UpsertAsync(definition, cancellationToken);

        public ValueTask<AgentScheduleRecord?> GetAsync(string scheduleId, CancellationToken cancellationToken = default) => inner.GetAsync(scheduleId, cancellationToken);

        public ValueTask<IReadOnlyList<AgentScheduleRecord>> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);

        public ValueTask<bool> PauseAsync(string scheduleId, CancellationToken cancellationToken = default) => inner.PauseAsync(scheduleId, cancellationToken);

        public ValueTask<bool> ResumeAsync(string scheduleId, CancellationToken cancellationToken = default) => inner.ResumeAsync(scheduleId, cancellationToken);

        public ValueTask<bool> RemoveAsync(string scheduleId, CancellationToken cancellationToken = default) => inner.RemoveAsync(scheduleId, cancellationToken);

        public ValueTask<bool> TryAdvanceAsync(string scheduleId, DateTimeOffset expectedNextRunAtUtc, DateTimeOffset newNextRunAtUtc, DateTimeOffset lastTriggeredAtUtc, CancellationToken cancellationToken = default) =>
            inner.TryAdvanceAsync(scheduleId, expectedNextRunAtUtc, newNextRunAtUtc, lastTriggeredAtUtc, cancellationToken);
    }

    [Test]
    public async Task HostedLoop_KeepsRunningAfterAFailedTick_AndSubmitsOnceTheStoreRecovers()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("scheduler-flaky");
        try
        {
            var clock = new ManualClock(DateTimeOffset.Parse("2026-11-03T09:00:10Z"));
            var store = new SqliteAgentScheduleStore(path, new ManualClock(Start));
            await store.UpsertAsync(Daily(), ct);
            var flaky = new FlakyScheduleStore(store, failures: 3);
            var backend = new InMemoryAgentRunBackend(clock);
            using var service = new AgentRunSchedulerService(
                flaky,
                backend,
                Options.Create(new AgentRunSchedulerOptions { PollInterval = TimeSpan.FromMilliseconds(25) }),
                NullLogger<AgentRunSchedulerService>.Instance,
                clock);

            await service.StartAsync(ct);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while ((await store.GetAsync("daily", ct))!.LastTriggeredAtUtc is null && DateTime.UtcNow < deadline)
                await Task.Delay(50, ct);
            await service.StopAsync(ct);

            Assert.That(flaky.Calls, Is.GreaterThan(3), "The loop stopped after a failed tick.");
            Assert.That(await DrainAsync(backend, ct), Has.Count.EqualTo(1));
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Test]
    public async Task HostedLoop_StopsPromptly_WhenTheHostStops()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var h = new SchedulerHarness(new AgentRunSchedulerOptions { PollInterval = TimeSpan.FromMinutes(10) });

        await h.Service.StartAsync(ct);
        var stop = h.Service.StopAsync(ct);

        Assert.That(await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(5), ct)), Is.SameAs(stop),
            "StopAsync waited for the 10-minute poll interval.");
        await stop;
    }
}
