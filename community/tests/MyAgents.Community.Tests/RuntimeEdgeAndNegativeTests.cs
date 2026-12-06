using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Chat;
using MyAgents.Runtime.Workers;
using MyAgents.Runtime.Workers.Sqlite;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class RuntimeEdgeAndNegativeTests
{
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private string _tempDir = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"myagents-edge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    private static JsonTypeInfo<T> GetTypeInfo<T>() => s_jsonOptions.GetTypeInfo<T>();

    // --- RFC 0002 Negative Cases ---

    [Test]
    public async Task ChatAgentRunHandler_rejects_legacy_checkpoint_without_TurnCheckpoint()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(new ScriptedChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))));
        services.AddMyAgentsChatRuntime();
        await using var provider = services.BuildServiceProvider();

        var handler = new ChatAgentRunHandler(
            "legacy-check",
            provider.GetRequiredService<IAgentSessionFactory>(),
            new AgentDefinition("a", []),
            GetTypeInfo<IReadOnlyList<AgentMessage>>(),
            GetTypeInfo<ChatAgentRunCheckpoint>(),
            GetTypeInfo<ToolApprovalDecision>(),
            GetTypeInfo<AgentTurnResult>());

        var legacyCheckpoint = new ChatAgentRunCheckpoint(
            [AgentMessage.FromText("user", "hi")],
            PendingToolApproval: null,
            TurnCheckpoint: null);
        var lease = new AgentRunLease(
            "run-legacy",
            new AgentRunRequest("legacy-check", "[]"),
            "lease-1",
            "w1",
            1,
            1,
            3,
            DateTimeOffset.UtcNow.AddMinutes(1),
            CheckpointJson: JsonSerializer.Serialize(legacyCheckpoint, GetTypeInfo<ChatAgentRunCheckpoint>()));

        var ctx = new AgentRunContext(lease, (_, _) => ValueTask.FromResult(true));

        Assert.ThrowsAsync<InvalidOperationException>(async () => await handler.ExecuteAsync(ctx));
    }

    [Test]
    public async Task ChatAgentRunHandler_aborts_turn_when_lease_is_lost_during_checkpoint_save()
    {
        var modelCalls = 0;
        var chatClient = new ScriptedChatClient(
            _ =>
            {
                modelCalls++;
                return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("c1", "step1", new Dictionary<string, object?>())]));
            },
            _ =>
            {
                modelCalls++;
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Should never reach round 2."));
            });

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddMyAgentsChatRuntime();
        await using var provider = services.BuildServiceProvider();

        var tools = new ToolsFeature().AddFunction(() => "ok", name: "step1", description: "Step 1");
        var handler = new ChatAgentRunHandler(
            "lease-loss",
            provider.GetRequiredService<IAgentSessionFactory>(),
            new AgentDefinition("lease-agent", [tools]),
            GetTypeInfo<IReadOnlyList<AgentMessage>>(),
            GetTypeInfo<ChatAgentRunCheckpoint>(),
            GetTypeInfo<ToolApprovalDecision>(),
            GetTypeInfo<AgentTurnResult>());

        var inputJson = JsonSerializer.Serialize<IReadOnlyList<AgentMessage>>(
            [AgentMessage.FromText("user", "run")],
            GetTypeInfo<IReadOnlyList<AgentMessage>>());
        var lease = new AgentRunLease(
            "run-lost-lease",
            new AgentRunRequest("lease-loss", inputJson),
            "lease-1",
            "w1",
            1,
            1,
            3,
            DateTimeOffset.UtcNow.AddMinutes(1));

        // Simulate lease loss: SaveCheckpointAsync returns false
        var ctx = new AgentRunContext(lease, (_, _) => ValueTask.FromResult(false));

        Assert.ThrowsAsync<InvalidOperationException>(async () => await handler.ExecuteAsync(ctx));
        Assert.That(modelCalls, Is.EqualTo(1), "Turn must abort immediately when checkpoint save reports lease loss.");
    }

    // --- RFC 0003 Edge & Negative Cases ---

    [Test]
    public async Task CatchUpAll_paces_backlog_across_ticks_using_MaxCatchUpOccurrences()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var dbPath = Path.Combine(_tempDir, "catchup-cap.db");
        var backend = new SqliteAgentRunBackend(dbPath, clock);
        var store = new SqliteAgentScheduleStore(dbPath, clock);

        await store.UpsertAsync(new AgentScheduleDefinition(
            "paced-job",
            "0 * * * *",
            "h1",
            "{}",
            MissedPolicy: MissedOccurrencePolicy.CatchUpAll));

        // 5 missed occurrences: 11:00, 12:00, 13:00, 14:00, 15:00
        clock.Advance(TimeSpan.FromHours(5) + TimeSpan.FromMinutes(5));

        var scheduler = new AgentRunSchedulerService(
            store,
            backend,
            Options.Create(new AgentRunSchedulerOptions { MaxCatchUpOccurrences = 2 }),
            NullLogger<AgentRunSchedulerService>.Instance,
            clock);

        var tick1 = await scheduler.TickAsync();
        var tick2 = await scheduler.TickAsync();
        var tick3 = await scheduler.TickAsync();
        var tick4 = await scheduler.TickAsync();

        Assert.Multiple(() =>
        {
            Assert.That(tick1, Is.EqualTo(2));
            Assert.That(tick2, Is.EqualTo(2));
            Assert.That(tick3, Is.EqualTo(1));
            Assert.That(tick4, Is.EqualTo(0));
        });
    }

    [Test]
    public async Task Skip_policy_fires_at_exact_GraceWindow_boundary()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var dbPath = Path.Combine(_tempDir, "grace-exact.db");
        var backend = new SqliteAgentRunBackend(dbPath, clock);
        var store = new SqliteAgentScheduleStore(dbPath, clock);

        await store.UpsertAsync(new AgentScheduleDefinition("grace-job", "0 * * * *", "h1", "{}", MissedPolicy: MissedOccurrencePolicy.Skip));

        var scheduler = new AgentRunSchedulerService(
            store,
            backend,
            Options.Create(new AgentRunSchedulerOptions { GraceWindow = TimeSpan.FromMinutes(2) }),
            NullLogger<AgentRunSchedulerService>.Instance,
            clock);

        // 11:02:00 UTC -> exactly equal to 2-minute grace window of 11:00 -> fires 1
        clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(2));
        Assert.That(await scheduler.TickAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task Skip_policy_skips_immediately_past_GraceWindow_boundary()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var dbPath = Path.Combine(_tempDir, "grace-past.db");
        var backend = new SqliteAgentRunBackend(dbPath, clock);
        var store = new SqliteAgentScheduleStore(dbPath, clock);

        await store.UpsertAsync(new AgentScheduleDefinition("grace-job", "0 * * * *", "h1", "{}", MissedPolicy: MissedOccurrencePolicy.Skip));

        var scheduler = new AgentRunSchedulerService(
            store,
            backend,
            Options.Create(new AgentRunSchedulerOptions { GraceWindow = TimeSpan.FromMinutes(2) }),
            NullLogger<AgentRunSchedulerService>.Instance,
            clock);

        // 11:02:00 + 1 tick UTC -> strictly past 2-minute grace window of 11:00 -> skips (fires 0)
        clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(2) + TimeSpan.FromTicks(1));
        Assert.That(await scheduler.TickAsync(), Is.EqualTo(0));
    }

    [Test]
    public void AgentRunSchedulerOptions_Validate_rejects_invalid_values()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AgentRunSchedulerOptions { PollInterval = TimeSpan.Zero }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new AgentRunSchedulerOptions { GraceWindow = TimeSpan.FromSeconds(-1) }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new AgentRunSchedulerOptions { MaxCatchUpOccurrences = 0 }.Validate());
    }

    // --- RFC 0004 Negative Cases ---

    [Test]
    public void ExecutionBudget_Validate_rejects_non_positive_limits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExecutionBudget(MaxTotalTokens: 0).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExecutionBudget(MaxTotalTokens: -5).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExecutionBudget(MaxToolCalls: 0).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExecutionBudget(MaxDuration: TimeSpan.Zero).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExecutionBudget(MaxDuration: TimeSpan.FromMilliseconds(-1)).Validate());
    }

    // --- RFC 0006 & 0007 Negative Cases ---

    [Test]
    public void Default_IAgentRunBackend_ClaimAsync_fails_closed_when_ScopeKey_filter_is_supplied()
    {
        IAgentRunBackend legacyBackend = new LegacyUnfilteredBackend();

        Assert.ThrowsAsync<NotSupportedException>(async () =>
            await legacyBackend.ClaimAsync("w1", TimeSpan.FromMinutes(1), new AgentRunClaimFilter(ScopeKey: "tenant-a")));
    }

    [Test]
    public void Default_IAgentRunBackend_ClaimAsync_falls_back_when_ScopeKey_is_null()
    {
        IAgentRunBackend legacyBackend = new LegacyUnfilteredBackend();

        Assert.DoesNotThrowAsync(async () =>
            await legacyBackend.ClaimAsync("w1", TimeSpan.FromMinutes(1), new AgentRunClaimFilter(HandlerIds: ["h1"])));
    }

    [Test]
    public void TenantScopedRunBackend_rejects_mismatched_claim_filter_and_foreign_lease_mutations()
    {
        var dbPath = Path.Combine(_tempDir, "foreign-lease.db");
        var shared = new SqliteAgentRunBackend(dbPath);
        var tenantA = new TenantScopedRunBackend(shared, "tenant-a");

        Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await tenantA.ClaimAsync("w1", TimeSpan.FromMinutes(1), new AgentRunClaimFilter(ScopeKey: "tenant-b")));

        var foreignLease = new AgentRunLease(
            "run-b",
            new AgentRunRequest("h1", "{}", ScopeKey: "tenant-b"),
            "lease-b",
            "w1",
            1,
            1,
            3,
            DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await tenantA.CompleteAsync(foreignLease));
        Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await tenantA.RenewLeaseAsync(foreignLease, TimeSpan.FromMinutes(1)));
        Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await tenantA.FailAsync(foreignLease, new AgentRunFailure("err", "msg", false)));
    }

    private sealed class LegacyUnfilteredBackend : IAgentRunBackend
    {
        public ValueTask<AgentRunSubmission> SubmitAsync(AgentRunRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<AgentRunRecord?> GetAsync(string runId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<AgentRunLease?> ClaimAsync(string workerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default) => ValueTask.FromResult<AgentRunLease?>(null);
        public ValueTask<AgentRunLeaseRenewal> RenewLeaseAsync(AgentRunLease lease, TimeSpan leaseDuration, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<bool> SaveCheckpointAsync(AgentRunLease lease, string checkpointJson, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<bool> CompleteAsync(AgentRunLease lease, string? outputJson = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<bool> WaitForInputAsync(AgentRunLease lease, string checkpointJson, string pendingInputDescription, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<bool> ResumeAsync(string runId, string resumeInputJson, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<bool> RetryAsync(AgentRunLease lease, AgentRunFailure failure, TimeSpan retryDelay, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<bool> FailAsync(AgentRunLease lease, AgentRunFailure failure, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<bool> CancelAsync(string runId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class ScriptedChatClient(params Func<IEnumerable<ChatMessage>, ChatResponse>[] handlers) : IChatClient
    {
        private int _index;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(handlers[_index++](messages));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
