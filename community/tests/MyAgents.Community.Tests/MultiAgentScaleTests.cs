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

    [TestCase(AgentRunStatus.Queued)]
    [TestCase(AgentRunStatus.Leased)]
    [TestCase(AgentRunStatus.WaitingForInput)]
    [TestCase(AgentRunStatus.RetryScheduled)]
    public async Task AgentBatchCoordinator_TryFanInAsync_waits_for_every_nonterminal_child_status(AgentRunStatus childStatus)
    {
        var dbPath = NewDatabasePath("fanin-nonterminal");
        try
        {
            var backend = new SqliteAgentRunBackend(dbPath);
            var recordsTypeInfo = CreateRecordsTypeInfo();
            var parentRunId = await CreateWaitingParentAsync(backend);
            var childIds = await AgentBatchCoordinator.FanOutAsync(backend, "batch-nonterminal", [
                new AgentRunRequest("child", "{}")
            ]);

            if (childStatus is not AgentRunStatus.Queued)
            {
                var childLease = await backend.ClaimAsync("worker-child", TimeSpan.FromMinutes(1));
                Assert.That(childLease, Is.Not.Null);

                switch (childStatus)
                {
                    case AgentRunStatus.Leased:
                        break;
                    case AgentRunStatus.WaitingForInput:
                        await backend.WaitForInputAsync(childLease!, "{}", "Need input");
                        break;
                    case AgentRunStatus.RetryScheduled:
                        await backend.RetryAsync(
                            childLease!,
                            new AgentRunFailure("transient", "Retry later", Retryable: true),
                            TimeSpan.FromMinutes(5));
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(childStatus), childStatus, "Unexpected nonterminal status.");
                }
            }

            var child = await backend.GetAsync(childIds[0]);
            Assert.That(child!.Status, Is.EqualTo(childStatus));

            var fannedIn = await AgentBatchCoordinator.TryFanInAsync(
                backend,
                parentRunId,
                childIds,
                recordsTypeInfo);
            var parent = await backend.GetAsync(parentRunId);

            Assert.Multiple(() =>
            {
                Assert.That(fannedIn, Is.False);
                Assert.That(parent!.Status, Is.EqualTo(AgentRunStatus.WaitingForInput));
                Assert.That(parent.ResumeInputJson, Is.Null);
            });
        }
        finally
        {
            DeleteDatabase(dbPath);
        }
    }

    [Test]
    public async Task AgentBatchCoordinator_TryFanInAsync_resumes_after_retry_scheduled_child_completes()
    {
        var dbPath = NewDatabasePath("fanin-retry-completes");
        try
        {
            var backend = new SqliteAgentRunBackend(dbPath);
            var recordsTypeInfo = CreateRecordsTypeInfo();
            var parentRunId = await CreateWaitingParentAsync(backend);
            var childIds = await AgentBatchCoordinator.FanOutAsync(backend, "batch-retry-completes", [
                new AgentRunRequest("child", "{\"n\":1}"),
                new AgentRunRequest("child", "{\"n\":2}")
            ]);

            var completedLease = await backend.ClaimAsync("worker-child", TimeSpan.FromMinutes(1));
            var retryChildLease = await backend.ClaimAsync("worker-child", TimeSpan.FromMinutes(1));
            Assert.That(completedLease, Is.Not.Null);
            Assert.That(retryChildLease, Is.Not.Null);
            Assert.That(
                new[] { completedLease!.RunId, retryChildLease!.RunId },
                Is.EquivalentTo(childIds));

            await backend.CompleteAsync(completedLease, "{\"ok\":true}");
            await backend.RetryAsync(
                retryChildLease,
                new AgentRunFailure("transient", "Retry immediately", Retryable: true),
                TimeSpan.Zero);

            Assert.That(
                (await backend.GetAsync(retryChildLease.RunId))!.Status,
                Is.EqualTo(AgentRunStatus.RetryScheduled));
            Assert.That(
                await AgentBatchCoordinator.TryFanInAsync(backend, parentRunId, childIds, recordsTypeInfo),
                Is.False);

            var retryLease = await backend.ClaimAsync("worker-child", TimeSpan.FromMinutes(1));
            Assert.That(retryLease, Is.Not.Null);
            Assert.That(retryLease!.RunId, Is.EqualTo(retryChildLease.RunId));
            await backend.CompleteAsync(retryLease, "{\"ok\":true}");

            var fannedIn = await AgentBatchCoordinator.TryFanInAsync(
                backend,
                parentRunId,
                childIds,
                recordsTypeInfo);
            var parent = await backend.GetAsync(parentRunId);

            Assert.Multiple(() =>
            {
                Assert.That(fannedIn, Is.True);
                Assert.That(parent!.Status, Is.EqualTo(AgentRunStatus.Queued));
                Assert.That(parent.ResumeInputJson, Is.Not.Null);
            });

            var resumedChildren = JsonSerializer.Deserialize(parent!.ResumeInputJson!, recordsTypeInfo);
            Assert.That(resumedChildren, Has.Count.EqualTo(2));
            Assert.That(
                resumedChildren!.Select(static child => child.Status),
                Is.All.EqualTo(AgentRunStatus.Succeeded));
        }
        finally
        {
            DeleteDatabase(dbPath);
        }
    }

    [TestCase(AgentRunStatus.Succeeded)]
    [TestCase(AgentRunStatus.Failed)]
    [TestCase(AgentRunStatus.Cancelled)]
    [TestCase(AgentRunStatus.DeadlineExceeded)]
    public async Task AgentBatchCoordinator_TryFanInAsync_preserves_terminal_child_statuses(AgentRunStatus terminalStatus)
    {
        var dbPath = NewDatabasePath("fanin-terminal");
        try
        {
            var backend = new SqliteAgentRunBackend(dbPath);
            var recordsTypeInfo = CreateRecordsTypeInfo();
            var parentRunId = await CreateWaitingParentAsync(backend);
            var childIds = await AgentBatchCoordinator.FanOutAsync(backend, "batch-terminal", [
                new AgentRunRequest(
                    "child",
                    "{}",
                    Deadline: terminalStatus is AgentRunStatus.DeadlineExceeded
                        ? DateTimeOffset.UtcNow.AddMinutes(-1)
                        : null)
            ]);

            switch (terminalStatus)
            {
                case AgentRunStatus.Succeeded:
                {
                    var childLease = await backend.ClaimAsync("worker-child", TimeSpan.FromMinutes(1));
                    Assert.That(childLease, Is.Not.Null);
                    await backend.CompleteAsync(childLease!, "{\"ok\":true}");
                    break;
                }
                case AgentRunStatus.Failed:
                {
                    var childLease = await backend.ClaimAsync("worker-child", TimeSpan.FromMinutes(1));
                    Assert.That(childLease, Is.Not.Null);
                    await backend.FailAsync(
                        childLease!,
                        new AgentRunFailure("permanent", "Child failed", Retryable: false));
                    break;
                }
                case AgentRunStatus.Cancelled:
                    await backend.CancelAsync(childIds[0]);
                    break;
                case AgentRunStatus.DeadlineExceeded:
                {
                    var childLease = await backend.ClaimAsync("worker-child", TimeSpan.FromMinutes(1));
                    Assert.That(childLease, Is.Null);
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(terminalStatus), terminalStatus, "Unexpected terminal status.");
            }

            var child = await backend.GetAsync(childIds[0]);
            Assert.That(child!.Status, Is.EqualTo(terminalStatus));

            var fannedIn = await AgentBatchCoordinator.TryFanInAsync(
                backend,
                parentRunId,
                childIds,
                recordsTypeInfo);
            var parent = await backend.GetAsync(parentRunId);

            Assert.Multiple(() =>
            {
                Assert.That(fannedIn, Is.True);
                Assert.That(parent!.Status, Is.EqualTo(AgentRunStatus.Queued));
                Assert.That(parent.ResumeInputJson, Is.Not.Null);
            });

            var resumedChildren = JsonSerializer.Deserialize(parent!.ResumeInputJson!, recordsTypeInfo);
            Assert.That(resumedChildren, Has.Count.EqualTo(1));
            Assert.That(resumedChildren![0].Status, Is.EqualTo(terminalStatus));
        }
        finally
        {
            DeleteDatabase(dbPath);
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

    private static JsonTypeInfo<IReadOnlyList<AgentRunRecord>> CreateRecordsTypeInfo() =>
        (JsonTypeInfo<IReadOnlyList<AgentRunRecord>>)JsonOptions.GetTypeInfo(typeof(IReadOnlyList<AgentRunRecord>));

    private static string NewDatabasePath(string scenario) =>
        Path.Combine(Path.GetTempPath(), $"myagents-{scenario}-{Guid.NewGuid():N}.db");

    private static async Task<string> CreateWaitingParentAsync(SqliteAgentRunBackend backend)
    {
        var parent = await backend.SubmitAsync(new AgentRunRequest("coordinator", "{}"));
        var parentLease = await backend.ClaimAsync("worker-parent", TimeSpan.FromMinutes(1));
        Assert.That(parentLease, Is.Not.Null);
        await backend.WaitForInputAsync(parentLease!, "{}", "Waiting for children");
        return parent.RunId;
    }

    private static void DeleteDatabase(string dbPath)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(dbPath))
            File.Delete(dbPath);
    }
}
