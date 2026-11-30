using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace MyAgents.Core;

/// <summary>
/// Shared OpenTelemetry primitives for the MyAgents framework.
/// Core middleware and higher-level features use these names so spans and
/// metrics remain consistent across runtimes and packages.
/// </summary>
public static class MyAgentsTelemetry
{
    /// <summary>
    /// The activity source name emitted by the framework.
    /// </summary>
    public const string ActivitySourceName = "MyAgents";

    /// <summary>
    /// The meter name emitted by the framework.
    /// </summary>
    public const string MeterName = "MyAgents";

    /// <summary>
    /// Framework version attached to telemetry primitives.
    /// </summary>
    public const string Version = "1.1.0";

    /// <summary>
    /// Shared activity source for turn- and tool-level spans.
    /// </summary>
    public static readonly ActivitySource ActivitySource = new(ActivitySourceName, Version);

    /// <summary>
    /// Shared meter for framework counters and histograms.
    /// </summary>
    public static readonly Meter Meter = new(MeterName, Version);

    /// <summary>
    /// Number of tool invocations performed by the framework.
    /// </summary>
    public static readonly Counter<long> ToolCalls = Meter.CreateCounter<long>(
        "agent.tool.calls",
        "{calls}",
        "Number of tool invocations.");

    /// <summary>
    /// Number of tool invocation failures observed by the framework.
    /// </summary>
    public static readonly Counter<long> ToolErrors = Meter.CreateCounter<long>(
        "agent.tool.errors",
        "{errors}",
        "Number of tool invocation failures.");

    /// <summary>
    /// Duration of tool invocations in milliseconds.
    /// </summary>
    public static readonly Histogram<double> ToolDuration = Meter.CreateHistogram<double>(
        "agent.tool.duration_ms",
        "ms",
        "Duration of tool invocations.");
}
