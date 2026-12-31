using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MyAgents.Agents;
using MyAgents.Core;

namespace MyAgents.Tests;

/// <summary>
/// Captures MyAgents' own telemetry (the "MyAgents" ActivitySource and Meter) during a
/// multi-tool turn: turn spans, tool spans, and turn/tool/token metrics.
/// Uses only the MyAgents telemetry primitives and the BCL listeners; no OpenTelemetry SDK.
/// </summary>
[TestFixture]
[Category("Integration")]
[CancelAfter(180_000)]
public sealed class TelemetryIntegrationTests
{
    private const string DuplicateTurnDurationDefect =
        "Known defect: https://github.com/OmniTechSolutionsCA/MyAgents-Community/issues/109 " +
        "(agent.turn.duration_ms is recorded twice per turn)";

    private IChatClient _chat = null!;

    private sealed record MetricSample(string Name, double Value, IReadOnlyDictionary<string, object?> Tags);

    private sealed record TurnCapture(Activity[] Spans, MetricSample[] Samples, AgentTurnResult Result);

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _chat = AgentTestKit.CreateChatClient();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        (_chat as IDisposable)?.Dispose();
    }

    private static MetricSample ToSample(string name, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var dict = new Dictionary<string, object?>();
        foreach (var tag in tags)
            dict[tag.Key] = tag.Value;
        return new MetricSample(name, value, dict);
    }

    private static Dictionary<string, object?> TagsOf(Activity activity) =>
        activity.TagObjects.ToDictionary(t => t.Key, t => t.Value);

    /// <summary>Runs one turn with two tool calls and returns the MyAgents spans and metric samples it produced.</summary>
    private async Task<TurnCapture> CaptureTwoToolTurnAsync(string sessionId, CancellationToken ct)
    {
        var activities = new ConcurrentQueue<Activity>();
        var metrics = new ConcurrentQueue<MetricSample>();

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MyAgentsTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => activities.Enqueue(activity),
        };
        ActivitySource.AddActivityListener(activityListener);

        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == MyAgentsTelemetry.MeterName)
                listener.EnableMeasurementEvents(instrument);
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            metrics.Enqueue(ToSample(instrument.Name, value, tags)));
        meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            metrics.Enqueue(ToSample(instrument.Name, value, tags)));
        meterListener.Start();

        // Look up the price and the quantity, then compute the total.
        Func<string, string> unitPrice = item => item.Trim().ToLowerInvariant().StartsWith("apple") ? "4" : "unknown";
        Func<string, string> orderQuantity = item => item.Trim().ToLowerInvariant().StartsWith("apple") ? "7" : "unknown";
        var pricing = new ToolsFeature();
        pricing.AddFunction(unitPrice, "get_unit_price", "Gets the unit price of an item in dollars.", JsonSerializerOptions.Default);
        pricing.AddFunction(orderQuantity, "get_order_quantity", "Gets the quantity ordered for an item.", JsonSerializerOptions.Default);

        var session = AgentTestKit.CreateSession(_chat, sessionId, [new TelemetryFeature(), pricing]);
        var result = await session.InvokeAsync(
            AgentTestKit.UserMessage(
                "What is the total cost of the apples in my order? Look up the unit price and the " +
                "ordered quantity with the tools, then multiply them and give the total in dollars."),
            ct);

        meterListener.RecordObservableInstruments();
        return new TurnCapture(activities.ToArray(), metrics.ToArray(), result);
    }

    [Test]
    public async Task Telemetry_CapturesTurnToolAndTokenStats()
    {
        var capture = await CaptureTwoToolTurnAsync("telemetry-1", TestContext.CurrentContext.CancellationToken);
        var spans = capture.Spans;
        var samples = capture.Samples;

        // Print what was captured, so the run is readable in the test output.
        TestContext.Out.WriteLine($"Reply: {AgentTestKit.AssistantText(capture.Result)}");
        TestContext.Out.WriteLine($"Spans captured: {spans.Length}");
        foreach (var span in spans)
        {
            var tags = string.Join(", ", TagsOf(span).Select(t => $"{t.Key}={t.Value}"));
            TestContext.Out.WriteLine($"  span {span.OperationName} ({span.Duration.TotalMilliseconds:F1} ms) [{tags}]");
        }
        TestContext.Out.WriteLine($"Metric samples captured: {samples.Length}");
        foreach (var group in samples.GroupBy(s => s.Name).OrderBy(g => g.Key))
        {
            TestContext.Out.WriteLine($"  metric {group.Key}: count={group.Count()} sum={group.Sum(s => s.Value):F1}");
        }

        var turnSpans = spans.Where(s => s.OperationName == "agent.turn").ToArray();
        var toolSpans = spans.Where(s => s.OperationName == "agent.tool").ToArray();

        Assert.That(turnSpans, Is.Not.Empty, "No agent.turn span was captured.");
        Assert.That(toolSpans.Length, Is.GreaterThanOrEqualTo(2), "Expected at least two agent.tool spans.");
        Assert.That(samples.Where(s => s.Name == "agent.tool.calls").Sum(s => s.Value),
            Is.GreaterThanOrEqualTo(2), "agent.tool.calls did not count both tool calls.");
        Assert.That(samples.Where(s => s.Name == "agent.turn.duration_ms"), Is.Not.Empty,
            "agent.turn.duration_ms was not recorded.");
        Assert.That(samples.Where(s => s.Name == "agent.turn.prompt_tokens").Sum(s => s.Value),
            Is.GreaterThan(0), "agent.turn.prompt_tokens was not recorded with a positive value.");
        Assert.That(samples.Where(s => s.Name == "agent.turn.completion_tokens").Sum(s => s.Value),
            Is.GreaterThan(0), "agent.turn.completion_tokens was not recorded with a positive value.");
    }

    [Test]
    [Ignore(DuplicateTurnDurationDefect)]
    public async Task Telemetry_TurnDurationIsRecordedOncePerTurn()
    {
        var capture = await CaptureTwoToolTurnAsync("telemetry-defect-1", TestContext.CurrentContext.CancellationToken);

        var turnSpanCount = capture.Spans.Count(s => s.OperationName == "agent.turn");
        var durationSampleCount = capture.Samples.Count(s => s.Name == "agent.turn.duration_ms");

        Assert.Multiple(() =>
        {
            Assert.That(turnSpanCount, Is.EqualTo(1), "Expected one agent.turn span per turn.");
            Assert.That(durationSampleCount, Is.EqualTo(1), "Expected one agent.turn.duration_ms sample per turn.");
        });
    }
}
