using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using MyAgents.Runtime.Workers.Sqlite;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class MultiAgentScaleTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    [Test]
    public async Task AgentBatchCoordinator_FanOutAsync_and_TryFanInAsync_resumes_parent_when_all_children_complete()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"myagents-fanout-{Guid.NewGuid():N}.db");
        try
        {
            var backend = new SqliteAgentRunBackend(dbPath);
            var recordsTypeInfo = (JsonTypeInfo<IReadOnlyList<AgentRunRecord>>)JsonOptions.GetTypeInfo(typeof(IReadOnlyList<AgentRunRecord>));

            var parentSub = await backend.SubmitAsync(new AgentRunRequest("coordinator", "{}"));
            var parentLease = await backend.ClaimAsync("worker-1", TimeSpan.FromMinutes(1));
            await backend.WaitForInputAsync(parentLease!, "{}", "Waiting for children");

            var childIds = await AgentBatchCoordinator.FanOutAsync(backend, "batch-1", [
                new AgentRunRequest("child", "{\"n\":1}"),
                new AgentRunRequest("child", "{\"n\":2}"),
                new AgentRunRequest("child", "{\"n\":3}")
            ]);

            Assert.That(childIds, Has.Count.EqualTo(3));
            Assert.That(await AgentBatchCoordinator.TryFanInAsync(backend, parentSub.RunId, childIds, recordsTypeInfo), Is.False);

            for (var i = 0; i < 3; i++)
            {
                var lease = await backend.ClaimAsync("worker-2", TimeSpan.FromMinutes(1));
                Assert.That(lease, Is.Not.Null);
                await backend.CompleteAsync(lease!, $"{{\"result\":{i + 1}}}");
            }

            var fannedIn = await AgentBatchCoordinator.TryFanInAsync(backend, parentSub.RunId, childIds, recordsTypeInfo);
            var parentRecord = await backend.GetAsync(parentSub.RunId);

            Assert.Multiple(() =>
            {
                Assert.That(fannedIn, Is.True);
                Assert.That(parentRecord!.Status, Is.EqualTo(AgentRunStatus.Queued));
                Assert.That(parentRecord.ResumeInputJson, Is.Not.Null);
            });

            var resumedChildren = JsonSerializer.Deserialize(parentRecord!.ResumeInputJson!, recordsTypeInfo);
            Assert.That(resumedChildren, Has.Count.EqualTo(3));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Test]
    public async Task AgentBatchCoordinator_TryFanInAsync_resumes_even_when_a_child_fails()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"myagents-fanout-fail-{Guid.NewGuid():N}.db");
        try
        {
            var backend = new SqliteAgentRunBackend(dbPath);
            var recordsTypeInfo = (JsonTypeInfo<IReadOnlyList<AgentRunRecord>>)JsonOptions.GetTypeInfo(typeof(IReadOnlyList<AgentRunRecord>));

            var parentSub = await backend.SubmitAsync(new AgentRunRequest("coordinator", "{}"));
            var parentLease = await backend.ClaimAsync("worker-1", TimeSpan.FromMinutes(1));
            await backend.WaitForInputAsync(parentLease!, "{}", "Waiting for children");

            var childIds = await AgentBatchCoordinator.FanOutAsync(backend, "batch-2", [
                new AgentRunRequest("child", "{\"n\":1}"),
                new AgentRunRequest("child", "{\"n\":2}")
            ]);

            var lease1 = await backend.ClaimAsync("worker-2", TimeSpan.FromMinutes(1));
            await backend.CompleteAsync(lease1!, "{\"ok\":true}");

            var lease2 = await backend.ClaimAsync("worker-2", TimeSpan.FromMinutes(1));
            await backend.FailAsync(lease2!, new AgentRunFailure("child_error", "Simulated failure"));

            var fannedIn = await AgentBatchCoordinator.TryFanInAsync(backend, parentSub.RunId, childIds, recordsTypeInfo);
            Assert.That(fannedIn, Is.True);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Test]
    public async Task AgentBatchCoordinator_TryFanInAsync_returns_false_for_empty_child_list()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"myagents-empty-{Guid.NewGuid():N}.db");
        try
        {
            var backend = new SqliteAgentRunBackend(dbPath);
            var recordsTypeInfo = (JsonTypeInfo<IReadOnlyList<AgentRunRecord>>)JsonOptions.GetTypeInfo(typeof(IReadOnlyList<AgentRunRecord>));

            var result = await AgentBatchCoordinator.TryFanInAsync(backend, "parent-1", [], recordsTypeInfo);
            Assert.That(result, Is.False);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Test]
    public async Task TokenBucketModelRateLimiter_enforces_maxConcurrentPerModel_and_releases_on_dispose()
    {
        using var limiter = new TokenBucketModelRateLimiter(maxConcurrentPerModel: 2, requestsPerMinute: 100);

        var p1 = await limiter.AcquireAsync("stub-model");
        var p2 = await limiter.AcquireAsync("stub-model");

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Assert.CatchAsync<OperationCanceledException>(async () =>
            await limiter.AcquireAsync("stub-model", cancellationToken: cts.Token));

        await p1.DisposeAsync();
        var p3 = await limiter.AcquireAsync("stub-model");
        await p2.DisposeAsync();
        await p3.DisposeAsync();
    }

    [Test]
    public async Task TokenBucketModelRateLimiter_isolates_buckets_per_modelId()
    {
        using var limiter = new TokenBucketModelRateLimiter(maxConcurrentPerModel: 1, requestsPerMinute: 100);

        var p1 = await limiter.AcquireAsync("stub-gpt-4o");
        var p2 = await limiter.AcquireAsync("stub-claude-sonnet");

        await p1.DisposeAsync();
        await p2.DisposeAsync();
    }

    [Test]
    public async Task TokenBucketModelRateLimiter_throttles_when_requestsPerMinute_is_exhausted()
    {
        using var limiter = new TokenBucketModelRateLimiter(maxConcurrentPerModel: 10, requestsPerMinute: 2);

        await (await limiter.AcquireAsync("rpm-model")).DisposeAsync();
        await (await limiter.AcquireAsync("rpm-model")).DisposeAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Assert.CatchAsync<OperationCanceledException>(async () =>
            await limiter.AcquireAsync("rpm-model", cancellationToken: cts.Token));
    }
}
