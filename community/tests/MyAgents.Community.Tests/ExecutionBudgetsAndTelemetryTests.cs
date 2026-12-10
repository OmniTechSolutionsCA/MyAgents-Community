using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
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
public sealed class ExecutionBudgetsAndTelemetryTests
{
    [Test]
    public async Task MaxTotalTokens_exceeded_aborts_turn_and_increments_budget_metric()
    {
        var toolInvocations = 0;
        var chatClient = new ScriptedChatClient(_ =>
            new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("c1", "noop", new Dictionary<string, object?>())]))
            {
                Usage = new UsageDetails { InputTokenCount = 60, OutputTokenCount = 50 }
            });

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddMyAgentsChatRuntime(opts =>
        {
            opts.DefaultExecutionBudget = new ExecutionBudget(MaxTotalTokens: 100);
        });

        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IAgentSessionFactory>();
        var tools = new ToolsFeature().AddFunction(() => { toolInvocations++; return "ok"; }, name: "noop", description: "Noop");
        await using var session = factory.CreateSession("budget-tok-1", new AgentDefinition("tok-agent", [tools]));

        using var metrics = new MetricCapture();

        var ex = Assert.ThrowsAsync<ExecutionBudgetExceededException>(async () =>
            await session.InvokeAsync([AgentMessage.FromText("user", "Hello")]));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Kind, Is.EqualTo(ExecutionBudgetKind.Tokens));
            Assert.That(ex.Limit, Is.EqualTo(100));
            Assert.That(ex.Observed, Is.EqualTo(110));
            Assert.That(toolInvocations, Is.EqualTo(0), "Tool batch must not execute once token budget is exceeded.");
            Assert.That(metrics.GetLongSum("agent.turn.budget_exceeded"), Is.GreaterThanOrEqualTo(1));
        });
    }

    [Test]
    public async Task MaxToolCalls_exceeded_aborts_before_executing_excess_batch()
    {
        var toolInvocations = 0;
        var chatClient = new ScriptedChatClient(_ =>
            new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("c1", "work", new Dictionary<string, object?>()),
                new FunctionCallContent("c2", "work", new Dictionary<string, object?>())
            ])));

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddMyAgentsChatRuntime(opts =>
        {
            opts.DefaultExecutionBudget = new ExecutionBudget(MaxToolCalls: 1);
        });

        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IAgentSessionFactory>();
        var tools = new ToolsFeature().AddFunction(() => { toolInvocations++; return "ok"; }, name: "work", description: "Work");
        await using var session = factory.CreateSession("budget-tools-1", new AgentDefinition("tool-budget-agent", [tools]));

        var ex = Assert.ThrowsAsync<ExecutionBudgetExceededException>(async () =>
            await session.InvokeAsync([AgentMessage.FromText("user", "Run two tools")]));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Kind, Is.EqualTo(ExecutionBudgetKind.ToolCalls));
            Assert.That(ex.Limit, Is.EqualTo(1));
            Assert.That(ex.Observed, Is.EqualTo(2));
            Assert.That(toolInvocations, Is.EqualTo(0));
        });
    }

    [Test]
    public async Task MaxDuration_exceeded_throws_ExecutionBudgetExceededException()
    {
        var chatClient = new DelayedChatClient(TimeSpan.FromMilliseconds(250));
        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddMyAgentsChatRuntime();

        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IAgentSessionFactory>();
        await using var session = factory.CreateSession("budget-dur-1", new AgentDefinition("dur-agent", []));

        var ex = Assert.ThrowsAsync<ExecutionBudgetExceededException>(async () =>
            await session.InvokeAsync(
                [AgentMessage.FromText("user", "Slow request")],
                ctx => ctx.Capabilities.Set(new ExecutionBudget(MaxDuration: TimeSpan.FromMilliseconds(40)))));

        Assert.That(ex!.Kind, Is.EqualTo(ExecutionBudgetKind.Duration));
    }

    [Test]
    public async Task Turn_and_scheduler_emit_otel_metrics()
    {
        using var metrics = new MetricCapture();

        // 1. Verify turn metrics
        var chatClient = new ScriptedChatClient(_ =>
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done"))
            {
                Usage = new UsageDetails { InputTokenCount = 12, OutputTokenCount = 8 }
            });
        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddMyAgentsChatRuntime();

        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IAgentSessionFactory>();
        await using var session = factory.CreateSession("otel-turn-1", new AgentDefinition("otel-agent", []));
        await session.InvokeAsync([AgentMessage.FromText("user", "Hi")]);

        // 2. Verify scheduler metrics
        var tempDir = Path.Combine(Path.GetTempPath(), $"myagents-otel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
            var dbPath = Path.Combine(tempDir, "sched-otel.db");
            var backend = new SqliteAgentRunBackend(dbPath, clock);
            var store = new SqliteAgentScheduleStore(dbPath, clock);
            await store.UpsertAsync(new AgentScheduleDefinition("otel-sched", "*/15 * * * *", "h1", "{}"));

            var scheduler = new AgentRunSchedulerService(
                store, backend, Options.Create(new AgentRunSchedulerOptions()), NullLogger<AgentRunSchedulerService>.Instance, clock);
            clock.Advance(TimeSpan.FromMinutes(15));
            await scheduler.TickAsync(CancellationToken.None);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        Assert.Multiple(() =>
        {
            Assert.That(metrics.GetLongSum("agent.turn.calls"), Is.GreaterThanOrEqualTo(1));
            Assert.That(metrics.GetLongSum("agent.turn.tokens.prompt"), Is.GreaterThanOrEqualTo(12));
            Assert.That(metrics.GetLongSum("agent.turn.tokens.completion"), Is.GreaterThanOrEqualTo(8));
            Assert.That(metrics.GetDoubleCount("agent.turn.duration_ms"), Is.GreaterThanOrEqualTo(1));
            Assert.That(metrics.GetLongSum("agent.schedule.ticks"), Is.GreaterThanOrEqualTo(1));
            Assert.That(metrics.GetLongSum("agent.schedule.submitted"), Is.GreaterThanOrEqualTo(1));
        });
    }

    /// <summary>W1: the streaming path enforces the tool-call budget (RFC 0004), as the non-streaming path does.</summary>
    [Test]
    public async Task Streaming_turn_enforces_the_tool_call_budget()
    {
        var toolInvocations = 0;
        var chatClient = new StreamingChatClient(_ =>
            new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("c1", "work", new Dictionary<string, object?>()),
                new FunctionCallContent("c2", "work", new Dictionary<string, object?>())
            ])));

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddMyAgentsChatRuntime(opts =>
        {
            opts.DefaultExecutionBudget = new ExecutionBudget(MaxToolCalls: 1);
        });

        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IAgentSessionFactory>();
        var tools = new ToolsFeature().AddFunction(() => { toolInvocations++; return "ok"; }, name: "work", description: "Work");
        await using var session = factory.CreateSession("budget-stream-tools", new AgentDefinition("stream-budget-agent", [tools]));

        var exception = Assert.ThrowsAsync<ExecutionBudgetExceededException>(async () =>
        {
            await foreach (var _ in session.InvokeStreamingAsync([AgentMessage.FromText("user", "Hello")]))
            {
            }
        });

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Kind, Is.EqualTo(ExecutionBudgetKind.ToolCalls));
            Assert.That(exception.Observed, Is.EqualTo(2));
            Assert.That(toolInvocations, Is.EqualTo(0), "The excess batch must not execute.");
        });
    }

    /// <summary>W1: streamed usage is charged to the token budget.</summary>
    [Test]
    public async Task Streaming_turn_enforces_the_token_budget()
    {
        var chatClient = new StreamingChatClient(_ =>
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done"))
            {
                Usage = new UsageDetails { InputTokenCount = 60, OutputTokenCount = 50 }
            });

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddMyAgentsChatRuntime(opts =>
        {
            opts.DefaultExecutionBudget = new ExecutionBudget(MaxTotalTokens: 100);
        });

        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IAgentSessionFactory>();
        var tools = new ToolsFeature().AddFunction(() => "ok", name: "noop", description: "Noop");
        await using var session = factory.CreateSession("budget-stream-tokens", new AgentDefinition("stream-token-agent", [tools]));

        var exception = Assert.ThrowsAsync<ExecutionBudgetExceededException>(async () =>
        {
            await foreach (var _ in session.InvokeStreamingAsync([AgentMessage.FromText("user", "Hello")]))
            {
            }
        });

        Assert.That(exception!.Kind, Is.EqualTo(ExecutionBudgetKind.Tokens));
    }

    private sealed class MetricCapture : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentDictionary<string, long> _longSums = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _doubleCounts = new(StringComparer.Ordinal);

        public MetricCapture()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == MyAgentsTelemetry.MeterName)
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
                _longSums.AddOrUpdate(instrument.Name, value, (_, current) => current + value));
            _listener.SetMeasurementEventCallback<double>((instrument, _, _, _) =>
                _doubleCounts.AddOrUpdate(instrument.Name, 1, (_, current) => current + 1));
            _listener.Start();
        }

        public long GetLongSum(string name) => _longSums.TryGetValue(name, out var v) ? v : 0;
        public int GetDoubleCount(string name) => _doubleCounts.TryGetValue(name, out var v) ? v : 0;
        public void Dispose() => _listener.Dispose();
    }

    private sealed class ScriptedChatClient(Func<IEnumerable<ChatMessage>, ChatResponse> handler) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(handler(messages));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class StreamingChatClient(Func<IEnumerable<ChatMessage>, ChatResponse> handler) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(handler(messages));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            foreach (var content in response.Messages[0].Contents)
                yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);
            if (response.Usage is not null)
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(response.Usage)]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class DelayedChatClient(TimeSpan delay) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Too late"));
        }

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
