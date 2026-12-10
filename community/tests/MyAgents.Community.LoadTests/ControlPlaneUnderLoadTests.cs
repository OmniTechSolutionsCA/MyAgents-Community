using System.Diagnostics;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using MyAgents.Runtime.Workers.Postgres;
using NUnit.Framework;

namespace MyAgents.Community.LoadTests;

/// <summary>
/// The control plane must stay usable while workers drain: pages are walked losslessly during the load, and no page
/// may turn into a table scan as the backlog moves under it.
/// </summary>
[TestFixture]
[Category("Load")]
public sealed class ControlPlaneUnderLoadTests
{
    private PostgresLoadServer _server = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp() => _server = await PostgresLoadServer.StartAsync();

    [OneTimeTearDown]
    public async Task OneTimeTearDown() => await _server.DisposeAsync();

    [Test]
    public async Task Pages_walk_every_run_losslessly_while_workers_drain()
    {
        const int runs = 2_000;
        var connectionString = await _server.CreateDatabaseAsync($"plane_{Guid.NewGuid():N}");
        await using var backend = await PostgresLoadServer.CreateBackendAsync(connectionString);

        var metrics = new LoadMetrics();
        var timed = new TimedRunBackend(backend, metrics);
        var handler = new LoadRunHandler();

        var submitted = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < runs; index++)
            submitted.Add((await timed.SubmitAsync(new AgentRunRequest(handler.HandlerId, "{\"n\":1}", ScopeKey: $"tenant-{index % 20}"))).RunId);

        await using var farm = await WorkerFarm.StartAsync(
            timed,
            handler,
            new AgentRunWorkerOptions
            {
                MaxConcurrentRuns = LoadBudgets.MaxConcurrentRuns,
                IdlePollInterval = TimeSpan.FromMilliseconds(10),
                LeaseDuration = TimeSpan.FromSeconds(30),
                LeaseRenewalInterval = TimeSpan.FromSeconds(10),
                WorkerId = "plane",
            });

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = 0;
        var walks = 0;
        while (handler.Completions < runs)
        {
            var page = await WalkOnceAsync(backend, metrics, seen, submitted);
            duplicates += page.Duplicates;
            walks++;

            Assert.That(
                page.Unsubmitted, Is.Zero,
                "a page returned a run that was never submitted: the query lost or invented rows");
        }

        await farm.StopAsync();

        // One final walk after the queue is quiet must see the complete set, exactly once each.
        var final = await WalkOnceAsync(backend, metrics, seen, submitted);
        duplicates += final.Duplicates;

        TestContext.Out.WriteLine(metrics.Describe($"{runs} runs, full walk while draining"));
        var artifact = LoadArtifact.Write(
            "control-plane",
            metrics,
            new Dictionary<string, object?>
            {
                ["scenario"] = "control-plane-under-load",
                ["runs"] = runs,
                ["pageSize"] = PageSize,
                ["runsSeen"] = seen.Count,
            });
        TestContext.Out.WriteLine($"artifact: {artifact}");

        Assert.Multiple(() =>
        {
            Assert.That(duplicates, Is.Zero, "keyset pagination returned a run twice");
            Assert.That(seen.Count, Is.EqualTo(submitted.Count), "every run appeared in a page");
            Assert.That(metrics.Page.P95, Is.LessThan(LoadBudgets.ControlPlanePageP95.TotalMilliseconds), $"page p95: {metrics.Page}");
        });
    }

    private const int PageSize = 100;

    private sealed record WalkResult(int Duplicates, int Unsubmitted);

    private static async Task<WalkResult> WalkOnceAsync(
        PostgresAgentRunBackend backend,
        LoadMetrics metrics,
        HashSet<string> seen,
        HashSet<string> submitted)
    {
        var duplicates = 0;
        var unsubmitted = 0;
        DateTimeOffset? createdBefore = null;
        string? createdBeforeRunId = null;

        var seenInWalk = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var started = Stopwatch.GetTimestamp();
            var page = await backend.ListRunsAsync(new AgentRunQuery(
                Limit: PageSize,
                CreatedBefore: createdBefore,
                CreatedBeforeRunId: createdBeforeRunId));
            metrics.RecordPage(Stopwatch.GetElapsedTime(started));

            if (page.Count == 0)
                return new WalkResult(duplicates, unsubmitted);

            foreach (var record in page)
            {
                if (!submitted.Contains(record.RunId))
                    unsubmitted++;

                seen.Add(record.RunId);
                if (!seenInWalk.Add(record.RunId))
                    duplicates++;
            }

            var last = page[^1];
            createdBefore = last.CreatedAt;
            createdBeforeRunId = last.RunId;
        }
    }
}
