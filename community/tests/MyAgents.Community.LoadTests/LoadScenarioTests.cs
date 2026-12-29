using System.Diagnostics;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using NUnit.Framework;

namespace MyAgents.Community.LoadTests;

/// <summary>
/// R6 load gate: a multi-tenant backlog on a real PostgreSQL server, driven by the shipped worker, asserted on
/// completeness, exact limit adherence, latency ceilings and the complexity of claiming.
/// </summary>
[TestFixture]
[Category("Load")]
public sealed class LoadScenarioTests
{
    private PostgresLoadServer _server = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp() => _server = await PostgresLoadServer.StartAsync();

    [OneTimeTearDown]
    public async Task OneTimeTearDown() => await _server.DisposeAsync();

    [Test]
    public async Task Multi_tenant_load_completes_within_budgets_and_leased_limits()
    {
        var database = $"load_{Guid.NewGuid():N}";
        var connectionString = await _server.CreateDatabaseAsync(database);
        var options = new AgentRunBackendOptions
        {
            MaxLeasedRunsPerScope = LoadBudgets.MaxLeasedRunsPerScope,
        };

        await using var backend = await PostgresLoadServer.CreateBackendAsync(connectionString, options);
        var metrics = new LoadMetrics();
        var timed = new TimedRunBackend(backend, metrics);
        var handler = new LoadRunHandler();

        var scopes = LoadBudgets.Scopes;
        var perScope = LoadBudgets.RunsPerScope;
        var total = scopes * perScope;

        for (var index = 0; index < total; index++)
        {
            var scope = $"tenant-{index % scopes}";
            await timed.SubmitAsync(new AgentRunRequest(handler.HandlerId, "{\"n\":1}", ScopeKey: scope));
        }

        var leasedViolations = 0;
        await using var farm = await WorkerFarm.StartAsync(
            timed,
            handler,
            new AgentRunWorkerOptions
            {
                MaxConcurrentRuns = LoadBudgets.MaxConcurrentRuns,
                IdlePollInterval = TimeSpan.FromMilliseconds(10),
                LeaseDuration = TimeSpan.FromSeconds(30),
                LeaseRenewalInterval = TimeSpan.FromSeconds(10),
                WorkerId = "load",
            });

        // Sample one scope per tick, round-robin: a whole-table aggregate twenty times a second would measure the
        // observer, not the workers. Each scope is still watched every 50 ticks (2.5 s at 50 scopes).
        var watch = Stopwatch.StartNew();
        var sample = 0;
        while (handler.Completions < total && watch.Elapsed < TimeSpan.FromMinutes(10))
        {
            var depth = await backend.GetQueueDepthsAsync($"tenant-{sample % scopes}");
            metrics.ObserveLeased(depth.Count == 0 ? 0 : depth[0].LeasedCount);
            if (depth.Count > 0 && depth[0].LeasedCount > LoadBudgets.MaxLeasedRunsPerScope)
                leasedViolations++;

            sample++;
            await Task.Delay(50);
        }

        await farm.StopAsync();
        watch.Stop();

        TestContext.Out.WriteLine(metrics.Describe(
            $"{total} runs across {scopes} scopes in {watch.Elapsed.TotalSeconds:F1}s " +
            $"({total / watch.Elapsed.TotalSeconds:F1} runs/s)"));

        var artifact = LoadArtifact.Write(
            "load",
            metrics,
            new Dictionary<string, object?>
            {
                ["scenario"] = "multi-tenant-load",
                ["scopes"] = scopes,
                ["runsPerScope"] = perScope,
                ["runs"] = total,
                ["completedRuns"] = handler.Completions,
                ["maxConcurrentRuns"] = LoadBudgets.MaxConcurrentRuns,
                ["maxLeasedRunsPerScope"] = LoadBudgets.MaxLeasedRunsPerScope,
                ["elapsedSeconds"] = watch.Elapsed.TotalSeconds,
                ["runsPerSecond"] = total / watch.Elapsed.TotalSeconds,
                ["runner"] = Environment.OSVersion.ToString(),
                ["processorCount"] = Environment.ProcessorCount,
            });
        TestContext.Out.WriteLine($"artifact: {artifact}");

        Assert.Multiple(() =>
        {
            Assert.That(handler.Completions, Is.EqualTo(total), "every submitted run executed");
            Assert.That(handler.Executions, Is.EqualTo(total), "no run executed twice without a lost lease");
            Assert.That(metrics.Failures, Is.Zero, "no transport or lifecycle failures");
            Assert.That(leasedViolations, Is.Zero, "the per-scope leased limit was never exceeded");
            Assert.That(metrics.PeakLeasedInOneScope, Is.LessThanOrEqualTo(LoadBudgets.MaxLeasedRunsPerScope));
            var throughput = total / watch.Elapsed.TotalSeconds;
            Assert.That(throughput, Is.GreaterThanOrEqualTo(LoadBudgets.MinRunsPerSecond),
                $"throughput {throughput:F1} runs/s is below the {LoadBudgets.MinRunsPerSecond:F0} runs/s floor");
            Assert.That(metrics.Submit.P95, Is.LessThan(LoadBudgets.SubmitP95.TotalMilliseconds), $"submit p95: {metrics.Submit}");
            Assert.That(metrics.Claim.P95, Is.LessThan(LoadBudgets.ClaimP95.TotalMilliseconds), $"claim p95: {metrics.Claim}");
            Assert.That(metrics.Complete.P95, Is.LessThan(LoadBudgets.CompleteP95.TotalMilliseconds), $"complete p95: {metrics.Complete}");
            Assert.That(metrics.Claim.P95, Is.LessThan(LoadBudgets.TailRatio * metrics.Claim.P50),
                $"claim tail is {metrics.Claim.P95 / Math.Max(metrics.Claim.P50, 0.001):F1}x its median: {metrics.Claim}");
            Assert.That(metrics.Complete.P95, Is.LessThan(LoadBudgets.TailRatio * metrics.Complete.P50),
                $"completion tail is {metrics.Complete.P95 / Math.Max(metrics.Complete.P50, 0.001):F1}x its median: {metrics.Complete}");
        });

        var succeeded = await PostgresLoadServer.CountAsync(connectionString, AgentRunStatus.Succeeded);
        var stillLeased = await PostgresLoadServer.CountAsync(connectionString, AgentRunStatus.Leased);

        Assert.Multiple(() =>
        {
            Assert.That(succeeded, Is.EqualTo(total), "every run is durable in a terminal success state");
            Assert.That(stillLeased, Is.Zero, "no lease was left behind");
        });
    }

    [Test]
    public async Task Idle_queue_polls_stay_cheap()
    {
        var connectionString = await _server.CreateDatabaseAsync($"idle_{Guid.NewGuid():N}");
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
                IdlePollInterval = TimeSpan.FromMilliseconds(10),
                LeaseDuration = TimeSpan.FromSeconds(30),
                LeaseRenewalInterval = TimeSpan.FromSeconds(10),
                WorkerId = "idle",
            });

        // An empty deployment: every claim misses. This is the cost a customer pays for an idle cluster.
        await Task.Delay(TimeSpan.FromSeconds(5));
        await farm.StopAsync();

        TestContext.Out.WriteLine(metrics.Describe($"idle queue, {LoadBudgets.MaxConcurrentRuns} workers"));

        Assert.Multiple(() =>
        {
            Assert.That(metrics.IdlePoll.Count, Is.GreaterThan(100), "the workers polled while idle");
            Assert.That(metrics.Claim.Count, Is.Zero, "no run was claimable");
            Assert.That(metrics.Failures, Is.Zero, "an idle queue produced no failures");
            Assert.That(
                metrics.IdlePoll.P95,
                Is.LessThan(LoadBudgets.IdlePollP95.TotalMilliseconds),
                $"an idle poll must not scan anything: {metrics.IdlePoll}");
        });
    }

    [Test]
    public async Task Claim_cost_does_not_grow_with_queue_depth()
    {
        var low = await MeasureClaimCostAsync(LoadBudgets.ClaimDepthLow);
        var high = await MeasureClaimCostAsync(LoadBudgets.ClaimDepthHigh);

        var sanityBound = LoadBudgets.DeepClaimSanityBoundMs(low);
        TestContext.Out.WriteLine(
            $"claim p50 at depth {LoadBudgets.ClaimDepthLow}: {low:F3}ms, " +
            $"at depth {LoadBudgets.ClaimDepthHigh}: {high:F3}ms, ratio {high / low:F2}x, " +
            $"sanity bound {sanityBound:F3}ms");

        Assert.Multiple(() =>
        {
            Assert.That(low, Is.GreaterThan(0), "the shallow probe produced a measurable claim");
            Assert.That(
                high / low,
                Is.LessThan(LoadBudgets.ClaimDepthRatio),
                $"claim cost must not scale with queue depth (shallow {low:F3}ms, deep {high:F3}ms)");
            Assert.That(
                high,
                Is.LessThan(sanityBound),
                $"deep claim {high:F3}ms exceeds the host-relative sanity bound {sanityBound:F3}ms " +
                $"(shallow {low:F3}ms)");
        });
    }

    /// <summary>Median claim latency on a queue seeded with <paramref name="depth"/> claimable runs.</summary>
    private async Task<double> MeasureClaimCostAsync(int depth)
    {
        var connectionString = await _server.CreateDatabaseAsync($"depth_{Guid.NewGuid():N}");
        await using var backend = await PostgresLoadServer.CreateBackendAsync(connectionString);

        for (var index = 0; index < depth; index++)
            await backend.SubmitAsync(new AgentRunRequest("load-noop", "{\"n\":1}", ScopeKey: $"s{index % 20}"));

        const int samples = 50;
        var timings = new List<double>(samples);
        for (var index = 0; index < samples; index++)
        {
            var started = Stopwatch.GetTimestamp();
            var lease = await backend.ClaimAsync($"probe-{index}", TimeSpan.FromMinutes(5));
            timings.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Assert.That(lease, Is.Not.Null, "a seeded queue always has a claimable run");
        }

        timings.Sort();
        return timings[timings.Count / 2];
    }
}
