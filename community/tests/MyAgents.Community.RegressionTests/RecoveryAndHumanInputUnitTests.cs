using Microsoft.Extensions.DependencyInjection;
using MyAgents.Core.Execution;
using MyAgents.Core.Workflows;
using MyAgents.Runtime.Workers.Sqlite;

namespace MyAgents.Tests;

/// <summary>Run recovery after a restart, and a workflow that pauses for a human reply.</summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class RecoveryAndHumanInputUnitTests
{
    public sealed record ApprovalState(string Step, string Decision);

    /// <summary>Pauses for a yes or no from a person, then records the reply.</summary>
    private sealed class ApprovalWorkflow : IWorkflow<ApprovalState>
    {
        public string Id => "approval-workflow";

        public int StateVersion => 1;

        public async ValueTask RunAsync(IWorkflowSession<ApprovalState> session, CancellationToken cancellationToken = default)
        {
            var pending = session.GetPendingHumanInput();
            if (pending is { StepId: "confirm-plan", Reply: not null })
            {
                session.State = session.State with
                {
                    Step = "decided",
                    Decision = pending.Reply.Trim().ToLowerInvariant(),
                };
                return;
            }

            await WorkflowSteps.RequestHumanInputAsync(session, "confirm-plan", "Approve the plan? (yes/no)", cancellationToken);
        }
    }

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
                // Best effort: the OS may still hold the file briefly.
            }
        }
    }

    [Test]
    public async Task Run_IsNotTakenFromAWorkerWhoseLeaseIsStillValid()
    {
        var path = TempPath("lease-valid");
        try
        {
            var clock = new ManualClock(DateTimeOffset.Parse("2026-11-03T12:00:00Z"));
            var backend = new SqliteAgentRunBackend(path, clock);
            await backend.SubmitAsync(new AgentRunRequest("handler", "{}"));
            Assert.That(await backend.ClaimAsync("worker-a", TimeSpan.FromSeconds(10)), Is.Not.Null);

            clock.Advance(TimeSpan.FromSeconds(5));
            var restarted = new SqliteAgentRunBackend(path, clock);

            Assert.That(await restarted.ClaimAsync("worker-b", TimeSpan.FromSeconds(10)), Is.Null,
                "A second worker claimed the run while the first worker's lease was still valid.");
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Test]
    public async Task Run_IsRecoveredAfterARestartOnceItsLeaseExpires()
    {
        var path = TempPath("lease-recover");
        try
        {
            var clock = new ManualClock(DateTimeOffset.Parse("2026-11-03T12:00:00Z"));
            var first = new SqliteAgentRunBackend(path, clock);
            var submission = await first.SubmitAsync(new AgentRunRequest("handler", "{}"));
            var staleLease = await first.ClaimAsync("worker-a", TimeSpan.FromSeconds(10));
            Assert.That(staleLease, Is.Not.Null, "The run was not claimed.");

            clock.Advance(TimeSpan.FromSeconds(11));
            var restarted = new SqliteAgentRunBackend(path, clock);
            var recovered = await restarted.ClaimAsync("worker-b", TimeSpan.FromSeconds(10));

            Assert.That(recovered, Is.Not.Null, "The expired lease was not recovered after the restart.");
            Assert.That(recovered!.Attempt, Is.EqualTo(2), "The recovered claim is not the second attempt.");
            Assert.That(recovered.FencingToken, Is.GreaterThan(staleLease!.FencingToken));

            Assert.That(await restarted.CompleteAsync(staleLease!), Is.False,
                "The stale worker could still complete the run after it was recovered.");
            Assert.That(await restarted.CompleteAsync(recovered, "\"done\""), Is.True,
                "The recovering worker could not complete the run.");
            Assert.That((await restarted.GetAsync(submission.RunId))!.Status, Is.EqualTo(AgentRunStatus.Succeeded));
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Test]
    public async Task HumanInput_PausesTheWorkflowAndResumesWithTheApproval()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var host = new WorkflowHost(AgentTestKit.CreateSessionFactory(
            new ScriptedChatClient(_ => "unused"),
            new ServiceCollection().BuildServiceProvider()));
        var workflow = new ApprovalWorkflow();

        var paused = await Assert.ThrowsAsync<HumanInputRequiredException>(() =>
            host.RunAsync(workflow, new ApprovalState("start", ""), ct).AsTask());

        var request = paused!.Snapshot.PendingHumanInput;
        Assert.That(request, Is.Not.Null, "The paused workflow did not ask for input.");
        Assert.That(request!.StepId, Is.EqualTo("confirm-plan"));
        Assert.That(request.Prompt, Is.EqualTo("Approve the plan? (yes/no)"));

        var resumed = await host.ResumeWithInputAsync(workflow, paused.Snapshot, " YES ", cancellationToken: ct);

        Assert.That(resumed.Step, Is.EqualTo("decided"));
        Assert.That(resumed.Decision, Is.EqualTo("yes"));
    }

    [Test]
    public async Task HumanInput_ADeclineIsRecordedAsTheDecision()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var host = new WorkflowHost(AgentTestKit.CreateSessionFactory(
            new ScriptedChatClient(_ => "unused"),
            new ServiceCollection().BuildServiceProvider()));
        var workflow = new ApprovalWorkflow();

        var paused = await Assert.ThrowsAsync<HumanInputRequiredException>(() =>
            host.RunAsync(workflow, new ApprovalState("start", ""), ct).AsTask());
        var resumed = await host.ResumeWithInputAsync(workflow, paused!.Snapshot, "no", cancellationToken: ct);

        Assert.That(resumed.Decision, Is.EqualTo("no"));
    }
}
