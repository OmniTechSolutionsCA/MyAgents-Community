using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Messaging;

namespace MyAgents.Tests;

/// <summary>
/// The logging feature, the model feature, and the agent channel feature, each checked through the turn it affects.
/// All run against a scripted model, so the results do not depend on lfm3.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class LoggingModelAndChannelUnitTests
{
    /// <summary>Captures every log entry as its formatted message, level and exception.</summary>
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Error)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                owner.Entries.Enqueue((logLevel, formatter(state, exception), exception));
        }
    }

    /// <summary>Lets a test observe the channel that the feature exposes to the turn, and publish from inside it.</summary>
    private sealed class ChannelProbeMiddleware(string publishAs, string? publishTo) : IAgentMiddleware
    {
        public IAgentChannel? SeenChannel { get; private set; }

        public async ValueTask<AgentTurnResult> InvokeAsync(
            AgentTurnContext context,
            Func<AgentTurnContext, CancellationToken, ValueTask<AgentTurnResult>> next,
            CancellationToken cancellationToken = default)
        {
            SeenChannel = context.Services.GetService<IAgentChannel>();
            if (SeenChannel is not null)
            {
                await SeenChannel.PublishAsync(
                    new ChannelEnvelope(
                        new AgentMessage("assistant", "hello from " + publishAs, null, null, null, null),
                        publishAs,
                        publishTo),
                    cancellationToken);
            }

            return await next(context, cancellationToken);
        }

        async IAsyncEnumerable<AgentTurnResult> IAgentMiddleware.InvokeStreamingAsync(
            AgentTurnContext context,
            Func<AgentTurnContext, CancellationToken, IAsyncEnumerable<AgentTurnResult>> next,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            SeenChannel = context.Services.GetService<IAgentChannel>();
            await foreach (var item in next(context, cancellationToken))
            {
                yield return item;
            }
        }
    }

    private static ChannelEnvelope Envelope(string text, string sender = "agent-a") =>
        new(new AgentMessage("assistant", text, null, null, null, null), sender);

    [Test]
    public async Task LoggingFeature_LogsTurnStartAndCompletion()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var provider = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Information).AddProvider(provider));
        var session = AgentTestKit.CreateSession(
            new ScriptedChatClient(_ => "Logged reply"),
            "log-session-1",
            [new LoggingFeature()],
            services.BuildServiceProvider());

        await session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct);

        var messages = provider.Entries.Select(e => e.Message).ToList();
        foreach (var message in messages)
            TestContext.Out.WriteLine($"[log] {message}");
        Assert.That(messages, Does.Contain("Agent turn started for session log-session-1"));
        Assert.That(
            messages.Any(m => m.StartsWith("Agent turn completed for session log-session-1 in ", StringComparison.Ordinal) &&
                              m.EndsWith("ms. Tool calls: 0", StringComparison.Ordinal)),
            Is.True,
            "No completion entry with the session, duration and tool-call count was logged.");
    }

    [Test]
    public async Task LoggingFeature_LogsAFailedTurnAsAnError()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var provider = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Information).AddProvider(provider));
        var session = AgentTestKit.CreateSession(
            new ScriptedChatClient(_ => throw new InvalidOperationException("model offline")),
            "log-session-2",
            [new LoggingFeature()],
            services.BuildServiceProvider());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct).AsTask());

        var failure = provider.Entries.SingleOrDefault(e => e.Level == LogLevel.Error);
        Assert.That(failure.Message, Is.Not.Null.And.Not.Empty, "No error entry was logged for the failed turn.");
        Assert.That(failure.Message, Does.StartWith("Agent turn failed for session log-session-2 after "));
        Assert.That(failure.Error, Is.TypeOf<InvalidOperationException>());
        Assert.That(failure.Error!.Message, Is.EqualTo("model offline"));
    }

    [Test]
    public async Task ModelFeature_SetsTheModelTheRuntimeSends_AndTheDefaultIsUsedWithoutIt()
    {
        var ct = TestContext.CurrentContext.CancellationToken;

        var declared = new RequestRecordingChatClient(new ScriptedChatClient(_ => "ok"));
        var declaredSession = AgentTestKit.CreateSession(declared, "model-declared", [new ModelFeature("custom-model:7b")]);
        await declaredSession.InvokeAsync(AgentTestKit.UserMessage("hello"), ct);

        var defaulted = new RequestRecordingChatClient(new ScriptedChatClient(_ => "ok"));
        var defaultSession = AgentTestKit.CreateSession(defaulted, "model-default", []);
        await defaultSession.InvokeAsync(AgentTestKit.UserMessage("hello"), ct);

        Assert.That(declared.ModelIds.Single(), Is.EqualTo("custom-model:7b"),
            "The declared model did not reach the chat client.");
        Assert.That(defaulted.ModelIds.Single(), Is.EqualTo(AgentTestKit.ModelId),
            "Without a ModelFeature the runtime default should be sent.");
    }

    [Test]
    public async Task ChannelFeature_ExposesTheSharedBusToTheTurn_AndDeliversWhatAnAgentPublishes()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var bus = new InMemoryAgentChannel();
        await using var listener = bus.Subscribe();
        var probe = new ChannelProbeMiddleware(publishAs: "agent-a", publishTo: "agent-b");
        var session = AgentTestKit.CreateSession(
            new ScriptedChatClient(_ => "done"),
            "channel-a",
            [new AgentChannelFeature(bus), new MiddlewareFeature(probe)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("go"), ct);

        Assert.That(probe.SeenChannel, Is.SameAs(bus), "The turn did not receive the channel the feature was given.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        ChannelEnvelope? received = null;
        await foreach (var envelope in listener.ReadAllAsync(timeout.Token))
        {
            received = envelope;
            break;
        }

        Assert.That(received, Is.Not.Null, "The agent's publish did not reach a subscriber.");
        Assert.That(received!.SenderAgentName, Is.EqualTo("agent-a"));
        Assert.That(received.TargetAgentName, Is.EqualTo("agent-b"));
        Assert.That(received.Message.Content, Is.EqualTo("hello from agent-a"));
        Assert.That(received.PublishedAt, Is.Not.Null, "The channel did not stamp the publish time.");
    }

    [Test]
    public async Task Channel_WhenASubscriberFallsBehind_TheExtraMessageIsDroppedWithoutAnError()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var bus = new InMemoryAgentChannel(capacity: 1);
        await using var slowSubscriber = bus.Subscribe();

        await bus.PublishAsync(Envelope("first"), ct);
        await bus.PublishAsync(Envelope("second"), ct); // the buffer is full: this must not throw

        var received = new List<string>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(300));
        try
        {
            await foreach (var envelope in slowSubscriber.ReadAllAsync(timeout.Token))
            {
                received.Add(envelope.Message.Content);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // Nothing more arrives: the read is stopped by the timeout, as intended.
        }

        Assert.That(received, Is.EqualTo(new[] { "first" }), "The subscriber received something other than the first message only.");
    }

    /// <summary>
    /// Defect #113: with BoundedChannelFullMode.DropWrite, Channel.Writer.TryWrite returns true even
    /// when the item is dropped, so InMemoryAgentChannel never sees a failed write and DroppedMessages stays 0.
    /// Observed on the published 2.2.0 package; a standalone System.Threading.Channels check returns true for both writes.
    /// </summary>
    [Test]
    [Ignore("Defect #113: DroppedMessages never increments, because TryWrite returns true for a dropped DropWrite item.")]
    public async Task Channel_DroppedMessages_CountsTheMessageThatWasDropped()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var bus = new InMemoryAgentChannel(capacity: 1);
        var dropped = new List<ChannelEnvelope>();
        bus.MessageDropped += dropped.Add;
        await using var slowSubscriber = bus.Subscribe();

        await bus.PublishAsync(Envelope("first"), ct);
        await bus.PublishAsync(Envelope("second"), ct);

        Assert.That(bus.DroppedMessages, Is.EqualTo(1), "The full buffer did not count a drop.");
        Assert.That(dropped.Single().Message.Content, Is.EqualTo("second"));
    }
}
