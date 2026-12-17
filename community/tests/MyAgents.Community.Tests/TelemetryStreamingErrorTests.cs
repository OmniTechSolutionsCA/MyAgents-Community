using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Runtime.Chat;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class TelemetryStreamingErrorTests
{
    [Test]
    public async Task Streaming_turn_failure_marks_the_span_as_error_and_counts_the_error()
    {
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == MyAgentsTelemetry.ActivitySourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Add,
        };
        ActivitySource.AddActivityListener(listener);

        using var metrics = new MetricCapture();
        var baselineErrors = metrics.GetLongSum("agent.turn.errors");

        var client = new ThrowingStreamingChatClient();
        var services = new ServiceCollection().BuildServiceProvider();
        var runtime = new ChatClientRuntime(client, Options.Create(new ChatClientRuntimeOptions()));
        await using var session = await new DefaultAgentSessionFactory(runtime, services)
            .CreateSessionAsync("stream-error-session", new AgentDefinition("community-agent", [new TelemetryFeature()]));

        Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in session.InvokeStreamingAsync([AgentMessage.FromText("user", "hi")]))
            {
            }
        });

        var streamingActivity = activities.Single(static a => a.OperationName == "agent.turn.streaming");
        Assert.Multiple(() =>
        {
            Assert.That(streamingActivity.Status, Is.EqualTo(ActivityStatusCode.Error));
            Assert.That(streamingActivity.StatusDescription, Is.EqualTo("stream exploded"));
            Assert.That(metrics.GetLongSum("agent.turn.errors"), Is.GreaterThanOrEqualTo(baselineErrors + 1));
        });
    }

    [Test]
    public async Task Successful_streaming_turn_leaves_the_span_status_unset_and_counts_no_error()
    {
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == MyAgentsTelemetry.ActivitySourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Add,
        };
        ActivitySource.AddActivityListener(listener);

        using var metrics = new MetricCapture();
        var baselineErrors = metrics.GetLongSum("agent.turn.errors");

        var client = new CompletedStreamingChatClient();
        var services = new ServiceCollection().BuildServiceProvider();
        var runtime = new ChatClientRuntime(client, Options.Create(new ChatClientRuntimeOptions()));
        await using var session = await new DefaultAgentSessionFactory(runtime, services)
            .CreateSessionAsync("stream-ok-session", new AgentDefinition("community-agent", [new TelemetryFeature()]));

        await foreach (var _ in session.InvokeStreamingAsync([AgentMessage.FromText("user", "hi")]))
        {
        }

        var streamingActivity = activities.Single(static a => a.OperationName == "agent.turn.streaming");
        Assert.Multiple(() =>
        {
            Assert.That(streamingActivity.Status, Is.EqualTo(ActivityStatusCode.Unset));
            Assert.That(metrics.GetLongSum("agent.turn.errors"), Is.EqualTo(baselineErrors));
        });
    }

    private sealed class ThrowingStreamingChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "partial");
            await Task.Yield();
            throw new InvalidOperationException("stream exploded");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class CompletedStreamingChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class MetricCapture : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentDictionary<string, long> _longSums = new(StringComparer.Ordinal);

        public MetricCapture()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == MyAgentsTelemetry.MeterName)
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
                _longSums.AddOrUpdate(instrument.Name, value, (_, current) => current + value));
            _listener.Start();
        }

        public long GetLongSum(string name) => _longSums.TryGetValue(name, out var v) ? v : 0;
        public void Dispose() => _listener.Dispose();
    }
}
