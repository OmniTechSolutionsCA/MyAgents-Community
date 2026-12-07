using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyAgents.Core.Execution;
using MyAgents.Core.Security;
using MyAgents.Runtime.Workers;
using MyAgents.Runtime.Workers.Sqlite;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class ControlPlaneTests
{
    [Test]
    public async Task AsyncLocalAgentTenantContextAccessor_flows_across_await_and_restores_nested_scopes()
    {
        var accessor = new AsyncLocalAgentTenantContextAccessor();
        Assert.That(accessor.Current, Is.Null);

        using (accessor.BeginScope(new AgentTenantContext("tenant-a")))
        {
            Assert.That(accessor.Current?.TenantId, Is.EqualTo("tenant-a"));
            await Task.Yield();
            Assert.That(accessor.Current?.TenantId, Is.EqualTo("tenant-a"));

            using (accessor.BeginScope(new AgentTenantContext("tenant-b")))
            {
                Assert.That(accessor.Current?.TenantId, Is.EqualTo("tenant-b"));
            }

            Assert.That(accessor.Current?.TenantId, Is.EqualTo("tenant-a"));
        }

        Assert.That(accessor.Current, Is.Null);
    }

    [Test]
    public async Task AgentRunWorkerService_propagates_ScopeKey_into_IAgentTenantContextAccessor()
    {
        var backend = new InMemoryAgentRunBackend();
        var accessor = new AsyncLocalAgentTenantContextAccessor();
        string? observedTenant = null;
        var executed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new DelegateRunHandler("tenant-echo", (ctx, ct) =>
        {
            observedTenant = accessor.Current?.TenantId;
            executed.TrySetResult();
            return ValueTask.FromResult(AgentRunHandlerResult.Completed("{}"));
        });

        await backend.SubmitAsync(new AgentRunRequest("tenant-echo", "{}", ScopeKey: "acme"));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAgentRunBackend>(backend);
        services.AddSingleton<IAgentRunHandler>(handler);
        services.AddSingleton<IAgentTenantContextAccessor>(accessor);
        services.AddMyAgentsRunWorker(opts =>
        {
            opts.IdlePollInterval = TimeSpan.FromMilliseconds(10);
            opts.LeaseDuration = TimeSpan.FromSeconds(30);
        });

        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetRequiredService<IHostedService>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await worker.StartAsync(cts.Token);
        await executed.Task.WaitAsync(cts.Token);
        await worker.StopAsync(CancellationToken.None);

        Assert.That(observedTenant, Is.EqualTo("acme"));
        Assert.That(accessor.Current, Is.Null);
    }

    [Test]
    public async Task InMemoryAgentRunBackend_enforces_per_tenant_quotas_with_global_fallback()
    {
        var quotas = new InMemoryAgentTenantQuotaProvider(
            new Dictionary<string, AgentTenantQuota>
            {
                ["free"] = new(MaxOutstandingRuns: 1),
                ["enterprise"] = new(MaxOutstandingRuns: 3)
            },
            defaultQuota: new AgentTenantQuota(MaxOutstandingRuns: 2));

        var backend = new InMemoryAgentRunBackend(
            timeProvider: null,
            options: new AgentRunBackendOptions { QuotaProvider = quotas });

        await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "free"));
        Assert.ThrowsAsync<AgentRunAdmissionRejectedException>(async () =>
            await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "free")));

        await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "enterprise"));
        await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "enterprise"));
        await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "enterprise"));
        Assert.ThrowsAsync<AgentRunAdmissionRejectedException>(async () =>
            await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "enterprise")));

        await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "default-tier"));
        await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "default-tier"));
        Assert.ThrowsAsync<AgentRunAdmissionRejectedException>(async () =>
            await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "default-tier")));
    }

    [Test]
    public async Task InMemoryAgentRunBackend_control_plane_lists_counts_and_replays_failed_runs()
    {
        var backend = new InMemoryAgentRunBackend();
        await VerifyControlPlaneAsync(backend);
    }

    [Test]
    public async Task SqliteAgentRunBackend_control_plane_lists_counts_and_replays_failed_runs()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"myagents-cp-{Guid.NewGuid():N}.db");
        try
        {
            var backend = new SqliteAgentRunBackend(dbPath);
            await VerifyControlPlaneAsync(backend);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
                File.Delete(dbPath);
        }
    }

    [Test]
    public async Task TenantScopedRunBackend_isolates_control_plane_queries_and_replay()
    {
        var inner = new InMemoryAgentRunBackend();
        var tenantA = new TenantScopedRunBackend(inner, new AgentTenantContext("tenant-a"));
        var tenantB = new TenantScopedRunBackend(inner, new AgentTenantContext("tenant-b"));

        var subB = await tenantB.SubmitAsync(new AgentRunRequest("h", "{\"b\":1}"));

        // Fail tenant-b's run
        var leaseB = await inner.ClaimAsync("w", TimeSpan.FromMinutes(1));
        Assert.That(leaseB, Is.Not.Null);
        await inner.FailAsync(leaseB!, new AgentRunFailure("boom", "failed", Retryable: false));

        var subA = await tenantA.SubmitAsync(new AgentRunRequest("h", "{\"a\":1}"));

        var listA = await tenantA.ListRunsAsync(new AgentRunQuery(ScopeKey: "tenant-b"));
        Assert.That(listA.Select(r => r.RunId), Is.EquivalentTo(new[] { subA.RunId }));

        var depthsA = await tenantA.GetQueueDepthsAsync("tenant-b");
        Assert.That(depthsA, Has.Count.EqualTo(1));
        Assert.That(depthsA[0].ScopeKey, Is.EqualTo("tenant-a"));
        Assert.That(depthsA[0].QueuedCount, Is.EqualTo(1));

        // Tenant A cannot replay Tenant B's failed run
        var crossReplay = await tenantA.ReplayAsync(subB.RunId);
        Assert.That(crossReplay, Is.Null);

        // Tenant B can replay its own failed run
        var ownReplay = await tenantB.ReplayAsync(subB.RunId);
        Assert.That(ownReplay, Is.Not.Null);
        Assert.That(ownReplay!.RunId, Is.Not.EqualTo(subB.RunId));
    }

    private static async Task VerifyControlPlaneAsync(IAgentRunBackend backend)
    {
        var cp = (IAgentRunControlPlane)backend;
        var s1 = await backend.SubmitAsync(new AgentRunRequest("h1", "{\"n\":1}", ScopeKey: "t1", IdempotencyKey: "k1"));

        // Fail s1
        var lease1 = await backend.ClaimAsync("w1", TimeSpan.FromMinutes(1));
        Assert.That(lease1, Is.Not.Null);
        await backend.FailAsync(lease1!, new AgentRunFailure("err", "boom", Retryable: false));

        var s2 = await backend.SubmitAsync(new AgentRunRequest("h2", "{\"n\":2}", ScopeKey: "t1"));
        var s3 = await backend.SubmitAsync(new AgentRunRequest("h1", "{\"n\":3}", ScopeKey: "t2"));

        // List filtered by scope and status
        var failedT1 = await cp.ListRunsAsync(new AgentRunQuery(ScopeKey: "t1", Status: AgentRunStatus.Failed));
        Assert.That(failedT1, Has.Count.EqualTo(1));
        Assert.That(failedT1[0].RunId, Is.EqualTo(s1.RunId));

        // Queue depths
        var depths = await cp.GetQueueDepthsAsync();
        var t1Depth = depths.Single(d => d.ScopeKey == "t1");
        Assert.Multiple(() =>
        {
            Assert.That(t1Depth.QueuedCount, Is.EqualTo(1));
            Assert.That(t1Depth.FailedCount, Is.EqualTo(1));
            Assert.That(depths.Single(d => d.ScopeKey == "t2").QueuedCount, Is.EqualTo(1));
        });

        // Replay non-terminal run returns null
        Assert.That(await cp.ReplayAsync(s2.RunId), Is.Null);

        // Replay failed run creates a fresh queued run
        var replayed = await cp.ReplayAsync(s1.RunId);
        Assert.That(replayed, Is.Not.Null);
        Assert.That(replayed!.RunId, Is.Not.EqualTo(s1.RunId));
        var replayedRecord = await backend.GetAsync(replayed.RunId);
        Assert.That(replayedRecord, Is.Not.Null);
        Assert.That(replayedRecord!.Status, Is.EqualTo(AgentRunStatus.Queued));
        Assert.That(replayedRecord.Request.InputJson, Is.EqualTo("{\"n\":1}"));
        Assert.That(replayedRecord.Request.ScopeKey, Is.EqualTo("t1"));
        Assert.That(replayedRecord.Request.IdempotencyKey, Is.Null);
    }

    private sealed class DelegateRunHandler(
        string handlerId,
        Func<AgentRunContext, CancellationToken, ValueTask<AgentRunHandlerResult>> execute) : IAgentRunHandler
    {
        public string HandlerId { get; } = handlerId;

        public ValueTask<AgentRunHandlerResult> ExecuteAsync(
            AgentRunContext context,
            CancellationToken cancellationToken = default) =>
            execute(context, cancellationToken);
    }
}
