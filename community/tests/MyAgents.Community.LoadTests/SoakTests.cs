using System.Diagnostics;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using NUnit.Framework;

namespace MyAgents.Community.LoadTests;

/// <summary>
/// R6 soak gate. A steady arrival rate for thirty minutes, then the question a short load test cannot answer: did
/// anything leak? Leases, backlog rows, retries and managed memory are all measured against what the scenario
/// submitted, so a slow leak fails the gate instead of surfacing in a customer's cluster.
/// </summary>
[TestFixture]
[Category("Load")]
public sealed class SoakTests
{
    private PostgresLoadServer _server = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp() => _server = await PostgresLoadServer.StartAsync();

    [OneTimeTearDown]
    public async Task OneTimeTearDown() => await _server.DisposeAsync();

    [Test]
    public async Task Steady_load_for_the_soak_window_leaks_nothing()
    {
        var duration = LoadBudgets.SoakDuration;
        var rate = LoadBudgets.SoakRunsPerSecond;
        var connectionString = await _server.CreateDatabaseAsync($"soak_{Guid.NewGuid():N}");
        await using var backend = await PostgresLoadServer.CreateBackendAsync(connectionString);

        var metrics = new LoadMetrics();
        var timed = new TimedRunBackend(backend, metrics);
        var handler = new LoadRunHandler();

        await using var farm = await WorkerFarm.StartAsync(
            timed,
            handler,
            new AgentRunWorkerOptions
            {
                MaxConcurrentRuns = LoadBudgets.MaxConcurrentRuns,
                IdlePollInterval = TimeSpan.FromMilliseconds(20),
                LeaseDuration = TimeSpan.FromSeconds(30),
                LeaseRenewalInterval = TimeSpan.FromSeconds(10),
                WorkerId = "soak",
            });

        var heap = new List<(TimeSpan At, long Bytes)>();
        var sampling = SampleHeapAsync(heap, duration);
        var producing = ProduceAsync(timed, handler, duration, rate);
        var watch = Stopwatch.StartNew();

        var submitted = await producing;
        await sampling;
        watch.Stop();

        var drained = await WaitForDrainAsync(backend, TimeSpan.FromMinutes(5));

        var succeeded = await PostgresLoadServer.CountAsync(connectionString, AgentRunStatus.Succeeded);
        var failed = await PostgresLoadServer.CountAsync(connectionString, AgentRunStatus.Failed);
        var total = await PostgresLoadServer.CountAllAsync(connectionString);

        await farm.StopAsync();

        var firstHalf = heap.Take(heap.Count / 2).Select(sample => sample.Bytes).DefaultIfEmpty(0).Max();
        var secondHalf = heap.Skip(heap.Count / 2).Select(sample => sample.Bytes).DefaultIfEmpty(0).Max();
        var allowed = (long)(firstHalf * LoadBudgets.SoakHeapGrowthFactor) + LoadBudgets.SoakHeapHeadroomBytes;

        TestContext.Out.WriteLine(metrics.Describe(
            $"soak {duration.TotalMinutes:F0} min at {rate}/s, {submitted} runs in {watch.Elapsed.TotalMinutes:F1} min " +
            $"({submitted / watch.Elapsed.TotalSeconds:F1} runs/s)"));
        TestContext.Out.WriteLine(
            $"heap first half max {firstHalf / 1024 / 1024:F1} MiB, second half max {secondHalf / 1024 / 1024:F1} MiB, " +
            $"allowed {allowed / 1024 / 1024:F1} MiB");

        var artifact = LoadArtifact.Write(
            "soak",
            metrics,
            new Dictionary<string, object?>
            {
                ["scenario"] = "soak",
                ["durationMinutes"] = duration.TotalMinutes,
                ["arrivalRatePerSecond"] = rate,
                ["submitted"] = submitted,
                ["succeededRows"] = succeeded,
                ["failedRows"] = failed,
                ["rows"] = total,
                ["drained"] = drained,
                ["heapFirstHalfBytes"] = firstHalf,
                ["heapSecondHalfBytes"] = secondHalf,
                ["heapAllowedBytes"] = allowed,
                ["runner"] = Environment.OSVersion.ToString(),
                ["processorCount"] = Environment.ProcessorCount,
            });
        TestContext.Out.WriteLine($"artifact: {artifact}");

        Assert.Multiple(() =>
        {
            Assert.That(drained, Is.True, "the queue drained after the soak stopped submitting");
            Assert.That(handler.Completions, Is.EqualTo(submitted), "every accepted run completed");
            Assert.That(handler.Executions, Is.EqualTo(submitted), "no run was executed twice (no lost lease)");
            Assert.That(succeeded, Is.EqualTo(submitted), "every run is a durable success");
            Assert.That(failed, Is.Zero, "no run failed during the soak");
            Assert.That(total, Is.EqualTo(submitted), "no rows were created beyond what the scenario submitted");
            Assert.That(metrics.Failures, Is.Zero, "no transport or lifecycle failures");
            Assert.That(secondHalf, Is.LessThanOrEqualTo(allowed), "managed memory stayed flat across the soak");
        });
    }

    private static async Task<long> ProduceAsync(
        IAgentRunBackend backend,
        LoadRunHandler handler,
        TimeSpan duration,
        int rate)
    {
        var interval = TimeSpan.FromSeconds(1.0 / rate);
        var deadline = Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency);
        long submitted = 0;

        using var timer = new PeriodicTimer(interval);
        while (Stopwatch.GetTimestamp() < deadline && await timer.WaitForNextTickAsync())
        {
            await backend.SubmitAsync(new AgentRunRequest(handler.HandlerId, "{\"n\":1}", ScopeKey: $"tenant-{submitted % 20}"));
            submitted++;
        }

        return submitted;
    }

    private static async Task SampleHeapAsync(List<(TimeSpan At, long Bytes)> samples, TimeSpan duration)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Max(5_000, duration.TotalMilliseconds / 20));
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < duration)
        {
            await Task.Delay(interval);
            samples.Add((Stopwatch.GetElapsedTime(started), GC.GetTotalMemory(forceFullCollection: true)));
        }
    }

    private static async Task<bool> WaitForDrainAsync(IAgentRunBackend backend, TimeSpan timeout)
    {
        if (backend is not IAgentRunControlPlane controlPlane)
            return false;

        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            var depths = await controlPlane.GetQueueDepthsAsync();
            if (depths.All(depth => depth is { QueuedCount: 0, LeasedCount: 0, WaitingForInputCount: 0 }))
                return true;

            await Task.Delay(100);
        }

        return false;
    }
}
