using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Messaging;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;

namespace MyAgents.Tests;

/// <summary>
/// Positive, negative and edge-case tests for LoggingFeature (turn start, completion and failure logs on both
/// paths) and for the in-process agent channel (fan-out, ordering, back-pressure, subscription lifetime).
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class LoggingAndChannelEdgeCaseUnitTests
{
    private sealed record Entry(LogLevel Level, EventId Id, string Message, Exception? Error);

    private sealed class CapturingLogger : ILogger<LoggingMiddleware>
    {
        public ConcurrentQueue<Entry> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue(new Entry(logLevel, eventId, formatter(state, exception), exception));
    }

    private sealed class ToolFeature(ITool tool) : IAgentFeature
    {
        public void Contribute(AgentAssembly assembly) => assembly.Tools.Add(tool);
        public ValueTask ContributeAsync(AgentAssembly assembly, CancellationToken cancellationToken)
        {
            Contribute(assembly);
            return ValueTask.CompletedTask;
        }
    }

    private static IAgentSession LoggedSession(Microsoft.Extensions.AI.IChatClient chat, CapturingLogger? logger, string id = "log-session", ITool? tool = null)
    {
        var features = new List<IAgentFeature> { new LoggingFeature() };
        if (logger is not null) features.Add(new ServiceFeature<ILogger<LoggingMiddleware>>(logger));
        if (tool is not null) features.Add(new ToolFeature(tool));
        return ToolPolicyKit.Session(chat, new ChatClientRuntimeOptions(), features, sessionId: id);
    }

    private static async Task DrainAsync(IAsyncEnumerable<AgentTurnResult> stream)
    {
        await foreach (var _ in stream)
        {
        }
    }

    // ======================= LoggingFeature =======================

    [Test]
    public async Task Logging_Success_LogsStartedThenCompleted_WithTheSessionAndEventIds()
    {
        var log = new CapturingLogger();
        await LoggedSession(new ScriptedChatClient(_ => "ok"), log, "sess-1").InvokeAsync(AgentTestKit.UserMessage("hi"));

        var entries = log.Entries.ToArray();
        Assert.That(entries.Select(e => e.Id.Id), Is.EqualTo(new[] { 1, 2 }));
        Assert.That(entries.All(e => e.Level == LogLevel.Information), Is.True);
        Assert.That(entries[0].Message, Does.Contain("sess-1"));
        Assert.That(entries[1].Message, Does.Contain("sess-1").And.Contain("Tool calls: 0"));
    }

    [Test]
    public async Task Logging_CompletedMessage_ReportsTheToolCallCount()
    {
        var log = new CapturingLogger();
        var tool = new ScriptedTool("lookup", (_, _, _) => Task.FromResult("v"));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 2));
        await LoggedSession(model, log, tool: tool).InvokeAsync(AgentTestKit.UserMessage("go"));
        Assert.That(log.Entries.Single(e => e.Id.Id == 2).Message, Does.Contain("Tool calls: 2"));
    }

    [Test]
    public async Task Logging_Failure_LogsAnErrorWithTheException_AndRethrows()
    {
        var log = new CapturingLogger();
        var ex = await Assert.CatchAsync(async () =>
            await LoggedSession(new ScriptedChatClient(_ => throw new InvalidOperationException("kaput")), log).InvokeAsync(AgentTestKit.UserMessage("hi")));
        Assert.That(ToolPolicyKit.FindInChain<InvalidOperationException>(ex), Is.Not.Null);

        var entries = log.Entries.ToArray();
        Assert.That(entries.Select(e => e.Id.Id), Is.EqualTo(new[] { 1, 3 }));
        Assert.That(entries[1].Level, Is.EqualTo(LogLevel.Error));
        Assert.That(ToolPolicyKit.FindInChain<InvalidOperationException>(entries[1].Error), Is.Not.Null);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Logging_Streaming_Success_LogsStartedThenCompletedOnce()
    {
        var log = new CapturingLogger();
        await DrainAsync(LoggedSession(new ScriptedChatClient(_ => "streamed"), log).InvokeStreamingAsync(AgentTestKit.UserMessage("hi")));
        Assert.That(log.Entries.Select(e => e.Id.Id), Is.EqualTo(new[] { 1, 2 }));
    }

    [Test]
    public async Task Logging_Streaming_Failure_LogsAnError()
    {
        var log = new CapturingLogger();
        await Assert.CatchAsync(async () =>
            await DrainAsync(LoggedSession(new ScriptedChatClient(_ => throw new InvalidOperationException("kaput")), log)
                .InvokeStreamingAsync(AgentTestKit.UserMessage("hi"))));
        Assert.That(log.Entries.Select(e => e.Id.Id), Is.EqualTo(new[] { 1, 3 }));
        Assert.That(log.Entries.Last().Level, Is.EqualTo(LogLevel.Error));
        await Task.CompletedTask;
    }

    [Test]
    public async Task Logging_Streaming_AbandonedEarly_LogsNoCompletionAndNoError()
    {
        // A consumer that stops reading has not seen a completed turn, nor a failure.
        var log = new CapturingLogger();
        await foreach (var _ in LoggedSession(new ScriptedChatClient(_ => "streamed"), log).InvokeStreamingAsync(AgentTestKit.UserMessage("hi")))
            break;
        Assert.That(log.Entries.Select(e => e.Id.Id), Is.EqualTo(new[] { 1 }));
    }

    [Test]
    public async Task Logging_WithoutALogger_TheTurnStillRuns()
    {
        var result = await LoggedSession(new ScriptedChatClient(_ => "quiet"), null).InvokeAsync(AgentTestKit.UserMessage("hi"));
        Assert.That(AgentTestKit.AssistantText(result), Does.Contain("quiet"));
        await Assert.CatchAsync(async () =>
            await LoggedSession(new ScriptedChatClient(_ => throw new InvalidOperationException("x")), null).InvokeAsync(AgentTestKit.UserMessage("hi")));
    }

    [Test]
    public async Task Logging_EachTurnLogsItsOwnPair()
    {
        var log = new CapturingLogger();
        var session = LoggedSession(new ScriptedChatClient(_ => "ok"), log);
        await session.InvokeAsync(AgentTestKit.UserMessage("1"));
        await session.InvokeAsync(AgentTestKit.UserMessage("2"));
        Assert.That(log.Entries.Select(e => e.Id.Id), Is.EqualTo(new[] { 1, 2, 1, 2 }));
    }

    // ======================= InMemoryAgentChannel =======================

    private static ChannelEnvelope Env(string text, string sender = "a", string? target = null, DateTimeOffset? at = null) =>
        new(new AgentMessage("assistant", text, null, null, null, null), sender, target, at);

    /// <summary>Reads what is already buffered, stopping once nothing arrives for a short while.</summary>
    private static async Task<List<string>> ReadBufferedAsync(IChannelSubscription sub, int expected, TimeSpan? wait = null)
    {
        var got = new List<string>();
        using var cts = new CancellationTokenSource(wait ?? TimeSpan.FromMilliseconds(300));
        try
        {
            await foreach (var e in sub.ReadAllAsync(cts.Token))
            {
                got.Add(e.Message.Content);
                if (got.Count == expected && wait is null) break;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }

        return got;
    }

    [Test]
    public async Task Channel_FansOutToEverySubscriber_InPublishOrder()
    {
        using var bus = new InMemoryAgentChannel();
        await using var s1 = bus.Subscribe();
        await using var s2 = bus.Subscribe();
        foreach (var t in new[] { "one", "two", "three" })
            await bus.PublishAsync(Env(t));

        Assert.That(await ReadBufferedAsync(s1, 3), Is.EqualTo(new[] { "one", "two", "three" }));
        Assert.That(await ReadBufferedAsync(s2, 3), Is.EqualTo(new[] { "one", "two", "three" }));
    }

    [Test]
    public async Task Channel_LateSubscriber_SeesOnlyLaterMessages()
    {
        using var bus = new InMemoryAgentChannel();
        await bus.PublishAsync(Env("before"));
        await using var late = bus.Subscribe();
        await bus.PublishAsync(Env("after"));
        Assert.That(await ReadBufferedAsync(late, 2), Is.EqualTo(new[] { "after" }));
    }

    [Test]
    public async Task Channel_PublishWithNoSubscribers_IsANoOp()
    {
        using var bus = new InMemoryAgentChannel(capacity: 1);
        await bus.PublishAsync(Env("nobody"));
        await bus.PublishAsync(Env("listening"));
        Assert.That(bus.DroppedMessages, Is.Zero);
    }

    [Test]
    public async Task Channel_PublishedAt_IsStampedWhenMissing_AndKeptWhenGiven()
    {
        using var bus = new InMemoryAgentChannel();
        await using var sub = bus.Subscribe();
        var given = new DateTimeOffset(2020, 5, 5, 0, 0, 0, TimeSpan.Zero);
        var before = DateTimeOffset.UtcNow;
        await bus.PublishAsync(Env("stamp"));
        await bus.PublishAsync(Env("keep", at: given));

        var got = new List<ChannelEnvelope>();
        await foreach (var e in sub.ReadAllAsync())
        {
            got.Add(e);
            if (got.Count == 2) break;
        }

        Assert.That(got[0].PublishedAt, Is.GreaterThanOrEqualTo(before).And.LessThanOrEqualTo(DateTimeOffset.UtcNow));
        Assert.That(got[1].PublishedAt, Is.EqualTo(given));
    }

    [Test]
    public async Task Channel_TargetedEnvelope_StillReachesEverySubscriber_WithItsTargetIntact()
    {
        // Subscriptions carry no agent identity, so delivery is always broadcast; the target is metadata for the reader.
        using var bus = new InMemoryAgentChannel();
        await using var s1 = bus.Subscribe();
        await using var s2 = bus.Subscribe();
        await bus.PublishAsync(Env("for-b", target: "b"));
        foreach (var s in new[] { s1, s2 })
        {
            await foreach (var e in s.ReadAllAsync())
            {
                Assert.That(e.TargetAgentName, Is.EqualTo("b"));
                break;
            }
        }
    }

    [Test]
    public async Task Channel_FullSubscriber_DoesNotBlockOrStarveOtherSubscribers()
    {
        using var bus = new InMemoryAgentChannel(capacity: 2);
        await using var slow = bus.Subscribe();
        await using var fast = bus.Subscribe();

        var fastGot = new List<string>();
        for (var i = 1; i <= 5; i++)
        {
            await bus.PublishAsync(Env($"m{i}"));
            await foreach (var e in fast.ReadAllAsync())
            {
                fastGot.Add(e.Message.Content);
                break;
            }
        }

        Assert.That(fastGot, Is.EqualTo(new[] { "m1", "m2", "m3", "m4", "m5" }));
        Assert.That(await ReadBufferedAsync(slow, 5, TimeSpan.FromMilliseconds(300)), Is.EqualTo(new[] { "m1", "m2" }),
            "A full subscriber should keep the oldest messages and drop the new ones.");
    }

    [Test]
    public async Task Channel_DisposedSubscription_EndsItsReadAndStopsReceiving()
    {
        using var bus = new InMemoryAgentChannel();
        var sub = bus.Subscribe();
        await using var other = bus.Subscribe();
        await bus.PublishAsync(Env("kept"));
        await sub.DisposeAsync();
        await sub.DisposeAsync(); // idempotent
        await bus.PublishAsync(Env("after-unsubscribe"));

        var got = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var e in sub.ReadAllAsync(cts.Token))
            got.Add(e.Message.Content);
        Assert.That(got, Is.EqualTo(new[] { "kept" }), "A disposed subscription should drain what it had and then end.");
        Assert.That(bus.DroppedMessages, Is.Zero, "Publishing after an unsubscribe is not a drop.");
        Assert.That(await ReadBufferedAsync(other, 2), Is.EqualTo(new[] { "kept", "after-unsubscribe" }));
    }

    [Test]
    public async Task Channel_DisposedBus_CompletesReaders_AndRejectsUse()
    {
        var bus = new InMemoryAgentChannel();
        var sub = bus.Subscribe();
        await bus.PublishAsync(Env("last"));
        bus.Dispose();
        bus.Dispose(); // idempotent

        var got = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var e in sub.ReadAllAsync(cts.Token))
            got.Add(e.Message.Content);
        Assert.That(got, Is.EqualTo(new[] { "last" }));

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await bus.PublishAsync(Env("x")));
        Assert.Throws<ObjectDisposedException>(() => bus.Subscribe());
        await sub.DisposeAsync();
    }

    [Test]
    public async Task Channel_PendingReader_ResumesWhenAMessageArrives()
    {
        using var bus = new InMemoryAgentChannel();
        await using var sub = bus.Subscribe();
        var read = Task.Run(async () =>
        {
            await foreach (var e in sub.ReadAllAsync())
                return e.Message.Content;
            return null;
        });
        await Task.Delay(50);
        Assert.That(read.IsCompleted, Is.False);
        await bus.PublishAsync(Env("wake"));
        Assert.That(await read.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo("wake"));
    }

    [Test]
    public async Task Channel_CancellingARead_ThrowsOperationCanceled()
    {
        using var bus = new InMemoryAgentChannel();
        await using var sub = bus.Subscribe();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.CatchAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in sub.ReadAllAsync(cts.Token))
            {
            }
        });
        await Task.CompletedTask;
    }

    [Test]
    public async Task Channel_PublishWithACancelledToken_IsRejected()
    {
        // The publish takes a CancellationToken; by .NET convention an already cancelled token stops the call.
        using var bus = new InMemoryAgentChannel();
        await using var sub = bus.Subscribe();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await bus.PublishAsync(Env("cancelled"), cts.Token),
            "PublishAsync ignored an already cancelled token.");
        Assert.That(await ReadBufferedAsync(sub, 1), Is.Empty, "A cancelled publish was delivered.");
    }

    [Test]
    public async Task Channel_ConcurrentPublishers_DeliverEveryMessageOnce()
    {
        using var bus = new InMemoryAgentChannel(capacity: 1000);
        await using var sub = bus.Subscribe();
        await Task.WhenAll(Enumerable.Range(0, 500).Select(i => Task.Run(async () => await bus.PublishAsync(Env($"m{i}")))));
        var got = await ReadBufferedAsync(sub, 500);
        Assert.That(got, Has.Count.EqualTo(500));
        Assert.That(got.Distinct().Count(), Is.EqualTo(500));
    }

    [Test]
    public async Task Channel_InvalidArguments_AreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new InMemoryAgentChannel(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new InMemoryAgentChannel(-5));
        using var bus = new InMemoryAgentChannel();
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await bus.PublishAsync(null!));
        Assert.Throws<ArgumentNullException>(() => _ = new AgentChannelFeature(null!));
    }

    [Test]
    public async Task ChannelFeature_DeclaresTheChannelCapability()
    {
        using var bus = new InMemoryAgentChannel();
        var assembly = new AgentAssembly();
        new AgentChannelFeature(bus).Contribute(assembly);
        Assert.That(assembly.Channel, Is.SameAs(bus));
        Assert.That(assembly.Capabilities, Does.Contain(AgentCapabilities.Channel));
        await Task.CompletedTask;
    }
}
