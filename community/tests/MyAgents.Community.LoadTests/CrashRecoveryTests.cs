using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using NUnit.Framework;

namespace MyAgents.Community.LoadTests;

/// <summary>
/// The crash path, end to end: a worker takes a run and dies without acknowledging it. 2.0 promises at-least-once
/// delivery with fencing, so the run must be claimed again after the lease expires, and the dead worker's lease must
/// not be able to overwrite the result — the failure mode that produces duplicate side effects.
/// </summary>
[TestFixture]
[Category("Load")]
public sealed class CrashRecoveryTests
{
    private PostgresLoadServer _server = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp() => _server = await PostgresLoadServer.StartAsync();

    [OneTimeTearDown]
    public async Task OneTimeTearDown() => await _server.DisposeAsync();

    [Test]
    public async Task A_worker_that_dies_mid_run_is_recovered_and_its_stale_lease_cannot_complete()
    {
        var connectionString = await _server.CreateDatabaseAsync($"crash_{Guid.NewGuid():N}");
        await using var backend = await PostgresLoadServer.CreateBackendAsync(connectionString);

        var metrics = new LoadMetrics();
        var timed = new TimedRunBackend(backend, metrics);
        var handler = new LoadRunHandler();

        var submission = await timed.SubmitAsync(new AgentRunRequest(handler.HandlerId, "{\"n\":1}", ScopeKey: "crash"));

        // A worker claims the run and disappears: the lease is never renewed, never completed.
        var ghostLease = await backend.ClaimAsync("ghost", TimeSpan.FromSeconds(2));
        Assert.That(ghostLease, Is.Not.Null, "the run was claimable");

        await using var farm = await WorkerFarm.StartAsync(
            timed,
            handler,
            new AgentRunWorkerOptions
            {
                MaxConcurrentRuns = 1,
                IdlePollInterval = TimeSpan.FromMilliseconds(20),
                LeaseDuration = TimeSpan.FromSeconds(2),
                LeaseRenewalInterval = TimeSpan.FromSeconds(1),
                BaseRetryDelay = TimeSpan.FromMilliseconds(100),
                MaximumRetryDelay = TimeSpan.FromMilliseconds(100),
                WorkerId = "recovery",
            });

        var record = await WaitForTerminalAsync(backend, submission.RunId, TimeSpan.FromSeconds(30));
        await farm.StopAsync();

        var ghostResultAccepted = await backend.CompleteAsync(ghostLease!, "{\"late\":true}");

        TestContext.Out.WriteLine(
            $"attempt={record.Attempt} status={record.Status} output={record.OutputJson} " +
            $"executions={handler.Executions} staleCompleteAccepted={ghostResultAccepted}");

        var artifact = LoadArtifact.Write(
            "crash-recovery",
            metrics,
            new Dictionary<string, object?>
            {
                ["scenario"] = "crash-recovery",
                ["attempt"] = record.Attempt,
                ["status"] = record.Status.ToString(),
                ["failureCode"] = record.FailureCode,
                ["handlerExecutions"] = handler.Executions,
                ["staleCompleteAccepted"] = ghostResultAccepted,
            });
        TestContext.Out.WriteLine($"artifact: {artifact}");

        Assert.Multiple(() =>
        {
            Assert.That(record.Status, Is.EqualTo(AgentRunStatus.Succeeded), "the run recovered on another worker");
            Assert.That(record.Attempt, Is.EqualTo(2), "the crashed attempt consumed an attempt");
            Assert.That(record.OutputJson, Does.Contain("ok"), "the recovering worker's result is what was stored");
            Assert.That(handler.Executions, Is.EqualTo(1), "the handler body ran once, in the recovering worker");
            Assert.That(ghostResultAccepted, Is.False, "a stale lease cannot write a result after fencing moved on");
            Assert.That(record.OutputJson, Is.Not.Contains("late"), "the stale result did not reach the record");
        });
    }

    private static async Task<AgentRunRecord> WaitForTerminalAsync(
        IAgentRunBackend backend,
        string runId,
        TimeSpan timeout)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            var record = await backend.GetAsync(runId);
            Assert.That(record, Is.Not.Null);
            if (record!.Status is AgentRunStatus.Succeeded or AgentRunStatus.Failed
                or AgentRunStatus.Cancelled or AgentRunStatus.DeadlineExceeded)
            {
                return record;
            }

            await Task.Delay(100);
        }

        Assert.Fail($"Run '{runId}' did not reach a terminal state within {timeout}.");
        throw new InvalidOperationException("unreachable");
    }
}
