using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;

namespace MyAgents.Tests;

/// <summary>
/// Positive, negative and edge-case tests for MyAgents' own telemetry: the "MyAgents" spans and metrics written by
/// TelemetryFeature, the runtime and tool calling, and the run trace records written to an IRunTraceSink.
/// Uses only the BCL ActivityListener and MeterListener; no OpenTelemetry SDK.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
[NonParallelizable]
public sealed class TelemetryEdgeCaseUnitTests
{
    private sealed record Sample(string Name, double Value, IReadOnlyDictionary<string, object?> Tags);

    /// <summary>Collects MyAgents spans and metric samples for one session id while it is alive.</summary>
    private sealed class Capture : IDisposable
    {
        private readonly string _sessionId;
        private readonly ActivityListener _activities;
        private readonly MeterListener _meters = new();
        private readonly ConcurrentQueue<Activity> _spans = new();
        private readonly ConcurrentQueue<Sample> _samples = new();

        public Capture(string sessionId)
        {
            _sessionId = sessionId;
            _activities = new ActivityListener
            {
                ShouldListenTo = s => s.Name == MyAgentsTelemetry.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a => _spans.Enqueue(a),
            };
            ActivitySource.AddActivityListener(_activities);
            _meters.InstrumentPublished = (i, l) => { if (i.Meter.Name == MyAgentsTelemetry.MeterName) l.EnableMeasurementEvents(i); };
            _meters.SetMeasurementEventCallback<long>((i, v, t, _) => _samples.Enqueue(ToSample(i.Name, v, t)));
            _meters.SetMeasurementEventCallback<double>((i, v, t, _) => _samples.Enqueue(ToSample(i.Name, v, t)));
            _meters.Start();
        }

        private static Sample ToSample(string name, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var d = new Dictionary<string, object?>();
            foreach (var t in tags) d[t.Key] = t.Value;
            return new Sample(name, value, d);
        }

        /// <summary>Spans tagged with this capture's session id.</summary>
        public Activity[] Spans => _spans.Where(a => Equals(a.GetTagItem("agent.session_id"), _sessionId)).ToArray();

        /// <summary>Samples of <paramref name="name"/> tagged with this capture's session id.</summary>
        public Sample[] Session(string name) =>
            _samples.Where(s => s.Name == name && s.Tags.TryGetValue("agent.session_id", out var id) && Equals(id, _sessionId)).ToArray();

        public Sample[] All(string name) => _samples.Where(s => s.Name == name).ToArray();

        public void Dispose()
        {
            _activities.Dispose();
            _meters.Dispose();
        }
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

    /// <summary>Replies with fixed text and reports fixed token usage.</summary>
    private sealed class UsageChatClient(int input, int output, string? modelId) : IChatClient
    {
        private ChatResponse Response() => new(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            Usage = new UsageDetails { InputTokenCount = input, OutputTokenCount = output, TotalTokenCount = input + output },
            ModelId = modelId,
        };

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Response());

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok") { ModelId = modelId };
            yield return new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { InputTokenCount = input, OutputTokenCount = output, TotalTokenCount = input + output })] };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static string NewId() => "tel-" + Guid.NewGuid().ToString("N");

    private static IAgentSession Session(IChatClient chat, string id, InMemoryRunTraceSink? sink, bool telemetry = true,
        ITool? tool = null, ToolErrorMode mode = ToolErrorMode.Throw)
    {
        var features = new List<IAgentFeature>();
        if (sink is not null) features.Add(new ServiceFeature<IRunTraceSink>(sink));
        if (telemetry) features.Add(new TelemetryFeature());
        if (tool is not null) features.Add(new ToolFeature(tool));
        return ToolPolicyKit.Session(chat, new ChatClientRuntimeOptions { ToolErrorMode = mode }, features, sessionId: id);
    }

    private static Exception Boom() => new InvalidOperationException("model exploded");

    // Both TelemetryFeature and the chat runtime open a span named "agent.turn". Only the runtime's carries "agent.model".
    private static bool IsFeatureTurn(Activity a) => a.OperationName == "agent.turn" && a.GetTagItem("agent.model") is null;
    private static bool IsRuntimeTurn(Activity a) => a.OperationName == "agent.turn" && a.GetTagItem("agent.model") is not null;

    [Test]
    public async Task RuntimeTurnSpan_IsNestedInTheFeatureSpan()
    {
        var id = NewId();
        using var cap = new Capture(id);
        await Session(new ScriptedChatClient(_ => "x"), id, null).InvokeAsync(AgentTestKit.UserMessage("hi"));
        var feature = cap.Spans.Single(IsFeatureTurn);
        var runtime = cap.Spans.Single(IsRuntimeTurn);
        Assert.That(runtime.ParentSpanId, Is.EqualTo(feature.SpanId));
        Assert.That(runtime.GetTagItem("agent.model"), Is.EqualTo(AgentTestKit.ModelId));
    }

    [Test]
    public async Task RuntimeTurnSpan_IsMarkedAsErrorWhenTheTurnFails()
    {
        // Without TelemetryFeature the runtime's own "agent.turn" span is the only turn span, so it alone has to
        // show that the turn failed.
        var id = NewId();
        using var cap = new Capture(id);
        await Assert.CatchAsync(async () =>
            await Session(new ScriptedChatClient(_ => throw Boom()), id, null, telemetry: false).InvokeAsync(AgentTestKit.UserMessage("hi")));
        var runtime = cap.Spans.Single(IsRuntimeTurn);
        Assert.That(runtime.Status, Is.EqualTo(ActivityStatusCode.Error), "The runtime's agent.turn span was left unmarked on failure.");
        await Task.CompletedTask;
    }

    // ======================= turn spans, metrics and trace records =======================

    [Test]
    public async Task Turn_Success_WritesASpan_AndStartedThenCompletedTraceRecords()
    {
        var id = NewId();
        var sink = new InMemoryRunTraceSink();
        using var cap = new Capture(id);

        var result = await Session(new ScriptedChatClient(_ => "hello"), id, sink).InvokeAsync(AgentTestKit.UserMessage("hi"));

        var span = cap.Spans.Single(IsFeatureTurn);
        Assert.That(span.Status, Is.Not.EqualTo(ActivityStatusCode.Error));
        Assert.That(span.GetTagItem("gen_ai.operation.name"), Is.EqualTo("chat.completion"));
        Assert.That(span.GetTagItem("agent.turn.tool_calls"), Is.EqualTo(0));

        var records = await sink.ListAsync(id);
        Assert.That(records.Select(r => r.EventKind), Is.EqualTo(new[] { RunEventKind.TurnStarted, RunEventKind.TurnCompleted }));
        Assert.That(records.All(r => r.RunId == id && r.SessionId == id), Is.True);
        var telemetry = JsonSerializer.Deserialize<AgentTurnTelemetry>(records[1].PayloadJson!);
        Assert.That(telemetry!.ToolCalls, Is.EqualTo(result.Telemetry.ToolCalls));
        Assert.That(cap.Session("agent.turn.errors"), Is.Empty);
    }

    [Test]
    public async Task Turn_Failure_MarksTheSpanAsError_AndCountsAnError()
    {
        var id = NewId();
        var sink = new InMemoryRunTraceSink();
        using var cap = new Capture(id);

        var ex = await Assert.CatchAsync(async () =>
            await Session(new ScriptedChatClient(_ => throw Boom()), id, sink).InvokeAsync(AgentTestKit.UserMessage("hi")));
        Assert.That(ToolPolicyKit.FindInChain<InvalidOperationException>(ex), Is.Not.Null);

        var span = cap.Spans.Single(IsFeatureTurn);
        Assert.That(span.Status, Is.EqualTo(ActivityStatusCode.Error));
        Assert.That(span.StatusDescription, Does.Contain("model exploded"));
        Assert.That(cap.Session("agent.turn.errors").Sum(s => s.Value), Is.EqualTo(1));

        var records = await sink.ListAsync(id);
        Assert.That(records.Select(r => r.EventKind), Is.EqualTo(new[] { RunEventKind.TurnStarted }),
            "A failed turn should not record TurnCompleted.");
    }

    [Test]
    public async Task Streaming_Success_WritesAStreamingSpan_AndBothTraceRecords()
    {
        var id = NewId();
        var sink = new InMemoryRunTraceSink();
        using var cap = new Capture(id);

        var chunks = 0;
        await foreach (var _ in Session(new ScriptedChatClient(_ => "streamed"), id, sink).InvokeStreamingAsync(AgentTestKit.UserMessage("hi")))
            chunks++;

        Assert.That(chunks, Is.GreaterThan(0));
        var span = cap.Spans.Single(a => a.OperationName == "agent.turn.streaming");
        Assert.That(span.Status, Is.Not.EqualTo(ActivityStatusCode.Error));
        var records = await sink.ListAsync(id);
        Assert.That(records.Select(r => r.EventKind), Is.EqualTo(new[] { RunEventKind.TurnStarted, RunEventKind.TurnCompleted }));
        Assert.That(records[0].PayloadJson, Is.EqualTo("streaming"));
    }

    [Test]
    public async Task Streaming_Failure_MarksTheSpanAsError()
    {
        // The non-streaming path marks its span as Error when the turn throws. A streaming turn that throws
        // should do the same.
        var id = NewId();
        using var cap = new Capture(id);

        await Assert.CatchAsync(async () =>
        {
            await foreach (var _ in Session(new ScriptedChatClient(_ => throw Boom()), id, null).InvokeStreamingAsync(AgentTestKit.UserMessage("hi")))
            {
            }
        });

        var span = cap.Spans.Single(a => a.OperationName == "agent.turn.streaming");
        Assert.That(span.Status, Is.EqualTo(ActivityStatusCode.Error), "A failed streaming turn left its span unmarked.");
    }

    [Test]
    public async Task Streaming_Failure_CountsATurnErrorForTheSession()
    {
        var id = NewId();
        using var cap = new Capture(id);

        await Assert.CatchAsync(async () =>
        {
            await foreach (var _ in Session(new ScriptedChatClient(_ => throw Boom()), id, null).InvokeStreamingAsync(AgentTestKit.UserMessage("hi")))
            {
            }
        });

        Assert.That(cap.Session("agent.turn.errors").Sum(s => s.Value), Is.EqualTo(1),
            "TelemetryMiddleware counted no agent.turn.errors for the session when streaming failed.");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Turn_TokenUsage_IsTaggedOnTheSpan_AndCounted()
    {
        var id = NewId();
        using var cap = new Capture(id);

        await Session(new UsageChatClient(7, 3, "model-x"), id, null).InvokeAsync(AgentTestKit.UserMessage("hi"));

        var span = cap.Spans.Single(IsFeatureTurn);
        Assert.That(span.GetTagItem("gen_ai.usage.input_tokens"), Is.EqualTo(7));
        Assert.That(span.GetTagItem("gen_ai.usage.output_tokens"), Is.EqualTo(3));
        Assert.That(span.GetTagItem("gen_ai.usage.total_tokens"), Is.EqualTo(10));
        Assert.That(cap.Session("agent.turn.prompt_tokens").Sum(s => s.Value), Is.EqualTo(7));
        Assert.That(cap.Session("agent.turn.completion_tokens").Sum(s => s.Value), Is.EqualTo(3));
        Assert.That(cap.Session("agent.turn.total_tokens").Sum(s => s.Value), Is.EqualTo(10));
    }

    [Test]
    public async Task Turn_WithoutTokenUsage_OmitsTokenTagsAndCounters()
    {
        var id = NewId();
        using var cap = new Capture(id);

        await Session(new ScriptedChatClient(_ => "no usage"), id, null).InvokeAsync(AgentTestKit.UserMessage("hi"));

        var span = cap.Spans.Single(IsFeatureTurn);
        Assert.That(span.GetTagItem("gen_ai.usage.input_tokens"), Is.Null);
        Assert.That(span.GetTagItem("gen_ai.usage.total_tokens"), Is.Null);
        Assert.That(cap.Session("agent.turn.prompt_tokens"), Is.Empty);
        Assert.That(cap.Session("agent.turn.total_tokens"), Is.Empty);
    }

    [Test]
    public async Task Turn_WithoutTelemetryFeature_WritesNoTurnSpanOrTraceRecords()
    {
        var id = NewId();
        var sink = new InMemoryRunTraceSink();
        using var cap = new Capture(id);

        await Session(new ScriptedChatClient(_ => "plain"), id, sink, telemetry: false).InvokeAsync(AgentTestKit.UserMessage("hi"));

        Assert.That(cap.Spans.Where(IsFeatureTurn), Is.Empty);
        Assert.That(cap.Spans.Where(a => a.OperationName == "agent.turn.streaming"), Is.Empty);
        Assert.That(cap.Spans.Count(IsRuntimeTurn), Is.EqualTo(1), "The runtime span is written regardless of the feature.");
        Assert.That(await sink.ListAsync(id), Is.Empty);
    }

    [Test]
    public async Task Turn_WithoutATraceSink_StillWritesTheSpan()
    {
        var id = NewId();
        using var cap = new Capture(id);
        var result = await Session(new ScriptedChatClient(_ => "fine"), id, null).InvokeAsync(AgentTestKit.UserMessage("hi"));
        Assert.That(AgentTestKit.AssistantText(result), Does.Contain("fine"));
        Assert.That(cap.Spans.Count(IsFeatureTurn), Is.EqualTo(1));
    }

    [Test]
    public async Task Turns_InTheSameSession_AppendToOneTrace()
    {
        var id = NewId();
        var sink = new InMemoryRunTraceSink();
        var session = Session(new ScriptedChatClient(_ => "again"), id, sink);
        await session.InvokeAsync(AgentTestKit.UserMessage("one"));
        await session.InvokeAsync(AgentTestKit.UserMessage("two"));
        var kinds = (await sink.ListAsync(id)).Select(r => r.EventKind).ToArray();
        Assert.That(kinds.Count(k => k == RunEventKind.TurnStarted), Is.EqualTo(2));
        Assert.That(kinds.Count(k => k == RunEventKind.TurnCompleted), Is.EqualTo(2));
    }

    // ======================= tool spans, metrics and trace records =======================

    [Test]
    public async Task Tool_Success_WritesASpanMetricsAndAToolCompletedRecord()
    {
        var id = NewId();
        var sink = new InMemoryRunTraceSink();
        using var cap = new Capture(id);
        var tool = new ScriptedTool("lookup", (_, _, _) => Task.FromResult("42"));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 1));

        var result = await Session(model, id, sink, tool: tool).InvokeAsync(AgentTestKit.UserMessage("go"));

        var span = cap.Spans.Single(a => a.OperationName == "agent.tool");
        Assert.That(span.GetTagItem("agent.tool.name"), Is.EqualTo("lookup"));
        Assert.That(span.GetTagItem("agent.tool.call_id"), Is.EqualTo("call-1"));
        Assert.That(span.GetTagItem("agent.tool.success"), Is.EqualTo(true));
        Assert.That(span.Status, Is.Not.EqualTo(ActivityStatusCode.Error));

        var calls = cap.Session("agent.tool.calls");
        Assert.That(calls.Sum(s => s.Value), Is.EqualTo(1));
        Assert.That(calls[0].Tags["agent.tool.name"], Is.EqualTo("lookup"));
        Assert.That(cap.Session("agent.tool.duration_ms"), Has.Length.EqualTo(1));
        Assert.That(cap.Session("agent.tool.errors"), Is.Empty);

        var done = (await sink.ListAsync(id)).Single(r => r.EventKind == RunEventKind.ToolCompleted);
        Assert.That(done.ToolName, Is.EqualTo("lookup"));
        Assert.That(done.RelatedId, Is.EqualTo("call-1"));
        Assert.That(done.PayloadJson, Is.EqualTo("42"));
        Assert.That(result.Telemetry.ToolCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task Tool_FailureReturnedToTheModel_IsMarkedOnTheSpanAndCounted()
    {
        var id = NewId();
        var sink = new InMemoryRunTraceSink();
        using var cap = new Capture(id);
        var tool = new ScriptedTool("flaky", (_, _, _) => throw new InvalidOperationException("disk on fire"));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("flaky", 1));

        await Session(model, id, sink, tool: tool, mode: ToolErrorMode.ReturnToModel).InvokeAsync(AgentTestKit.UserMessage("go"));

        var span = cap.Spans.Single(a => a.OperationName == "agent.tool");
        Assert.That(span.Status, Is.EqualTo(ActivityStatusCode.Error));
        Assert.That(span.GetTagItem("agent.tool.success"), Is.EqualTo(false));
        Assert.That(cap.Session("agent.tool.errors").Sum(s => s.Value), Is.EqualTo(1));
        Assert.That(cap.Session("agent.tool.calls").Sum(s => s.Value), Is.EqualTo(1), "A failed call is still a call.");

        var done = (await sink.ListAsync(id)).Single(r => r.EventKind == RunEventKind.ToolCompleted);
        Assert.That(done.PayloadJson, Does.Contain("disk on fire"));
        Assert.That((await sink.ListAsync(id)).Last().EventKind, Is.EqualTo(RunEventKind.TurnCompleted));
    }

    [Test]
    public async Task Tool_FailureThatEndsTheTurn_MarksBothSpansAsError()
    {
        var id = NewId();
        var sink = new InMemoryRunTraceSink();
        using var cap = new Capture(id);
        var tool = new ScriptedTool("flaky", (_, _, _) => throw new InvalidOperationException("disk on fire"));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("flaky", 1));

        await Assert.CatchAsync(async () => await Session(model, id, sink, tool: tool).InvokeAsync(AgentTestKit.UserMessage("go")));

        Assert.That(cap.Spans.Single(a => a.OperationName == "agent.tool").Status, Is.EqualTo(ActivityStatusCode.Error));
        Assert.That(cap.Spans.Single(IsFeatureTurn).Status, Is.EqualTo(ActivityStatusCode.Error));
        var kinds = (await sink.ListAsync(id)).Select(r => r.EventKind).ToArray();
        Assert.That(kinds, Does.Contain(RunEventKind.ToolCompleted));
        Assert.That(kinds, Does.Not.Contain(RunEventKind.TurnCompleted));
    }

    [Test]
    public async Task Tool_SpansAreChildrenOfTheTurnSpan()
    {
        var id = NewId();
        using var cap = new Capture(id);
        var tool = new ScriptedTool("lookup", (_, _, _) => Task.FromResult("x"));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 2));

        await Session(model, id, null, tool: tool).InvokeAsync(AgentTestKit.UserMessage("go"));

        var turn = cap.Spans.Single(IsFeatureTurn);
        var tools = cap.Spans.Where(a => a.OperationName == "agent.tool").ToArray();
        Assert.That(tools, Has.Length.EqualTo(2));
        Assert.That(tools.All(t => t.TraceId == turn.TraceId), Is.True);
        Assert.That(turn.GetTagItem("agent.turn.tool_calls"), Is.EqualTo(2));
    }

    // ======================= InMemoryRunTraceSink =======================

    private static RunTraceRecord Rec(string run, DateTimeOffset at, RunEventKind kind = RunEventKind.TurnStarted) => new(run, run, kind, at);

    [Test]
    public async Task Sink_ListsRecordsInTimeOrder_EvenWhenWrittenOutOfOrder()
    {
        var sink = new InMemoryRunTraceSink();
        var t = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await sink.RecordAsync(Rec("r", t.AddSeconds(2), RunEventKind.TurnCompleted));
        await sink.RecordAsync(Rec("r", t, RunEventKind.TurnStarted));
        await sink.RecordAsync(Rec("r", t.AddSeconds(1), RunEventKind.ToolCompleted));
        Assert.That((await sink.ListAsync("r")).Select(r => r.EventKind),
            Is.EqualTo(new[] { RunEventKind.TurnStarted, RunEventKind.ToolCompleted, RunEventKind.TurnCompleted }));
    }

    [Test]
    public async Task Sink_EqualTimestamps_KeepInsertionOrder()
    {
        var sink = new InMemoryRunTraceSink();
        var t = DateTimeOffset.UnixEpoch;
        foreach (var k in new[] { RunEventKind.TurnStarted, RunEventKind.ToolRequested, RunEventKind.ToolCompleted, RunEventKind.TurnCompleted })
            await sink.RecordAsync(Rec("r", t, k));
        Assert.That((await sink.ListAsync("r")).Select(r => r.EventKind),
            Is.EqualTo(new[] { RunEventKind.TurnStarted, RunEventKind.ToolRequested, RunEventKind.ToolCompleted, RunEventKind.TurnCompleted }));
    }

    [Test]
    public async Task Sink_RunIdsAreCaseInsensitive_AndUnknownRunsAreEmpty()
    {
        var sink = new InMemoryRunTraceSink();
        await sink.RecordAsync(Rec("Run-A", DateTimeOffset.UnixEpoch));
        Assert.That(await sink.ListAsync("run-a"), Has.Count.EqualTo(1));
        Assert.That(await sink.ListAsync("nope"), Is.Empty);
    }

    [Test]
    public async Task Sink_ListRunIds_MostRecentlyStartedFirst()
    {
        var sink = new InMemoryRunTraceSink();
        var t = DateTimeOffset.UnixEpoch;
        await sink.RecordAsync(Rec("old", t));
        await sink.RecordAsync(Rec("new", t.AddMinutes(5)));
        await sink.RecordAsync(Rec("mid", t.AddMinutes(2)));
        Assert.That(await sink.ListRunIdsAsync(), Is.EqualTo(new[] { "new", "mid", "old" }));
        Assert.That(await new InMemoryRunTraceSink().ListRunIdsAsync(), Is.Empty);
    }

    [Test]
    public async Task Sink_InvalidArgumentsAndCancellation_AreRejected()
    {
        var sink = new InMemoryRunTraceSink();
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await sink.RecordAsync(null!));
        await Assert.CatchAsync<ArgumentException>(async () => await sink.ListAsync(" "));
        await Assert.CatchAsync<ArgumentException>(async () => await sink.ListAsync(null!));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await sink.RecordAsync(Rec("r", DateTimeOffset.UnixEpoch), cts.Token));
        await Assert.CatchAsync<OperationCanceledException>(async () => await sink.ListAsync("r", cts.Token));
        Assert.That(await sink.ListAsync("r"), Is.Empty, "A cancelled write was stored.");
    }

    [Test]
    public async Task Sink_ConcurrentWriters_LoseNoRecords()
    {
        var sink = new InMemoryRunTraceSink();
        await Task.WhenAll(Enumerable.Range(0, 400).Select(i =>
            sink.RecordAsync(Rec(i % 4 == 0 ? "a" : "b", DateTimeOffset.UnixEpoch.AddTicks(i))).AsTask()));
        Assert.That((await sink.ListAsync("a")).Count + (await sink.ListAsync("b")).Count, Is.EqualTo(400));
    }

    [Test]
    public async Task Sink_ReturnedListIsASnapshot()
    {
        var sink = new InMemoryRunTraceSink();
        await sink.RecordAsync(Rec("r", DateTimeOffset.UnixEpoch));
        var before = await sink.ListAsync("r");
        await sink.RecordAsync(Rec("r", DateTimeOffset.UnixEpoch.AddSeconds(1)));
        Assert.That(before, Has.Count.EqualTo(1));
    }

    // ======================= telemetry identity =======================

    [Test]
    public void TelemetrySources_UseTheDocumentedNames()
    {
        Assert.That(MyAgentsTelemetry.ActivitySource.Name, Is.EqualTo("MyAgents"));
        Assert.That(MyAgentsTelemetry.Meter.Name, Is.EqualTo("MyAgents"));
        Assert.That(MyAgentsActivitySource.Source, Is.SameAs(MyAgentsTelemetry.ActivitySource));
        Assert.That(new AgentTurnTelemetry(TimeSpan.Zero).TotalTokens, Is.Null);
        Assert.That(new AgentTurnTelemetry(TimeSpan.Zero, PromptTokens: 4).TotalTokens, Is.EqualTo(4));
        Assert.That(new AgentTurnTelemetry(TimeSpan.Zero, CompletionTokens: 2).TotalTokens, Is.EqualTo(2));
    }
}
