using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Security;
using MyAgents.Runtime.Chat;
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

    [Test]
    public async Task InMemoryAgentRunBackend_enforces_per_tenant_MaxLeasedRuns_on_ClaimAsync()
    {
        var quotas = new InMemoryAgentTenantQuotaProvider(
            new Dictionary<string, AgentTenantQuota>
            {
                ["free"] = new(MaxLeasedRuns: 1),
                ["enterprise"] = new(MaxLeasedRuns: 2)
            });

        var backend = new InMemoryAgentRunBackend(
            timeProvider: null,
            options: new AgentRunBackendOptions { QuotaProvider = quotas });

        await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "free"));
        await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "free"));
        await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "enterprise"));
        await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "enterprise"));

        var l1 = await backend.ClaimAsync("w1", TimeSpan.FromMinutes(1));
        var l2 = await backend.ClaimAsync("w2", TimeSpan.FromMinutes(1));
        var l3 = await backend.ClaimAsync("w3", TimeSpan.FromMinutes(1));
        var l4 = await backend.ClaimAsync("w4", TimeSpan.FromMinutes(1));

        Assert.Multiple(() =>
        {
            Assert.That(l1?.Request.ScopeKey, Is.EqualTo("free"));
            Assert.That(l2?.Request.ScopeKey, Is.EqualTo("enterprise"));
            Assert.That(l3?.Request.ScopeKey, Is.EqualTo("enterprise"));
            Assert.That(l4, Is.Null, "Second free run must wait while 1 free run is leased.");
        });
    }

    [Test]
    public async Task ControlPlane_supports_CreatedBefore_cursor_and_ReplayBatchAsync()
    {
        var backend = new InMemoryAgentRunBackend();
        var s1 = await backend.SubmitAsync(new AgentRunRequest("h", "{\"n\":1}", ScopeKey: "t1"));
        var l1 = await backend.ClaimAsync("w1", TimeSpan.FromMinutes(1));
        await backend.FailAsync(l1!, new AgentRunFailure("e1", "m1", Retryable: false));

        await Task.Delay(15);
        var s2 = await backend.SubmitAsync(new AgentRunRequest("h", "{\"n\":2}", ScopeKey: "t1"));
        var l2 = await backend.ClaimAsync("w1", TimeSpan.FromMinutes(1));
        await backend.FailAsync(l2!, new AgentRunFailure("e2", "m2", Retryable: false));

        var r2 = await backend.GetAsync(s2.RunId);
        var older = await backend.ListRunsAsync(new AgentRunQuery(ScopeKey: "t1", CreatedBefore: r2!.CreatedAt));
        Assert.That(older.Select(r => r.RunId), Is.EqualTo(new[] { s1.RunId }));

        var replayed = await backend.ReplayBatchAsync(new AgentRunQuery(ScopeKey: "t1", Status: AgentRunStatus.Failed));
        Assert.That(replayed.Replayed, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ChatClientRuntime_applies_tenant_DefaultBudget_automatically()
    {
        var accessor = new AsyncLocalAgentTenantContextAccessor();
        var quotas = new InMemoryAgentTenantQuotaProvider(
            new Dictionary<string, AgentTenantQuota>
            {
                ["tight"] = new(DefaultBudget: new ExecutionBudget(MaxTotalTokens: 10))
            });

        var chatClient = new StubChatClient(new ChatResponse(new ChatMessage(ChatRole.Assistant, "hello"))
        {
            Usage = new UsageDetails { InputTokenCount = 20, OutputTokenCount = 20, TotalTokenCount = 40 }
        });

        var runtime = new ChatClientRuntime(chatClient, Options.Create(new ChatClientRuntimeOptions
        {
            TenantContextAccessor = accessor,
            TenantQuotaProvider = quotas
        }));

        await using var sp = new ServiceCollection().BuildServiceProvider();
        var agent = runtime.CreateAgent(new AgentDefinition("test", []), new AgentAssembly());
        using (accessor.BeginScope(new AgentTenantContext("tight")))
        {
            Assert.ThrowsAsync<ExecutionBudgetExceededException>(async () =>
                await agent.InvokeAsync(new AgentTurnContext("s1", [new AgentMessage("user", "hi")], new AgentTurnServices(sp))));
        }
    }

    private sealed class StubChatClient(ChatResponse response) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(response);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Test]
    public async Task AddMyAgentsRunWorker_registers_IAgentTenantContextAccessor_and_IAgentRunControlPlane()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAgentRunBackend>(new InMemoryAgentRunBackend());
        services.AddMyAgentsRunWorker();

        await using var provider = services.BuildServiceProvider();
        Assert.That(provider.GetService<IAgentTenantContextAccessor>(), Is.Not.Null);
        Assert.That(provider.GetService<IAgentRunControlPlane>(), Is.Not.Null);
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
        Assert.That(replayedRecord.Request.IdempotencyKey, Is.EqualTo(AgentRunReplay.CreateIdempotencyKey(s1.RunId)));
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
