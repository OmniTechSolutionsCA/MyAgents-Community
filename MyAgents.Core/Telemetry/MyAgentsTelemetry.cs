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

    /// <summary>Number of conversational turns executed.</summary>
    public static readonly Counter<long> TurnCalls = Meter.CreateCounter<long>(
        "agent.turn.calls",
        "{turns}",
        "Number of conversational turns executed.");

    /// <summary>Number of conversational turns that failed with an exception.</summary>
    public static readonly Counter<long> TurnErrors = Meter.CreateCounter<long>(
        "agent.turn.errors",
        "{errors}",
        "Number of conversational turn failures.");

    /// <summary>Duration of conversational turns in milliseconds.</summary>
    public static readonly Histogram<double> TurnDuration = Meter.CreateHistogram<double>(
        "agent.turn.duration_ms",
        "ms",
        "Duration of conversational turns.");

    /// <summary>Cumulative prompt tokens consumed by turns.</summary>
    public static readonly Counter<long> TurnPromptTokens = Meter.CreateCounter<long>(
        "agent.turn.tokens.prompt",
        "{tokens}",
        "Prompt tokens consumed by conversational turns.");

    /// <summary>Cumulative completion tokens produced by turns.</summary>
    public static readonly Counter<long> TurnCompletionTokens = Meter.CreateCounter<long>(
        "agent.turn.tokens.completion",
        "{tokens}",
        "Completion tokens produced by conversational turns.");

    /// <summary>Number of turns aborted due to an <see cref="Execution.ExecutionBudget"/> ceiling.</summary>
    public static readonly Counter<long> TurnBudgetExceeded = Meter.CreateCounter<long>(
        "agent.turn.budget_exceeded",
        "{events}",
        "Number of turns aborted due to an execution budget ceiling.");

    /// <summary>Number of durable agent runs claimed by workers.</summary>
    public static readonly Counter<long> RunsClaimed = Meter.CreateCounter<long>(
        "agent.run.claimed",
        "{runs}",
        "Number of durable agent runs claimed by workers.");

    /// <summary>Number of durable agent runs completed.</summary>
    public static readonly Counter<long> RunsCompleted = Meter.CreateCounter<long>(
        "agent.run.completed",
        "{runs}",
        "Number of durable agent runs completed.");

    /// <summary>Number of durable agent runs failed terminally.</summary>
    public static readonly Counter<long> RunsFailed = Meter.CreateCounter<long>(
        "agent.run.failed",
        "{runs}",
        "Number of durable agent runs failed.");

    /// <summary>Number of durable agent runs scheduled for retry.</summary>
    public static readonly Counter<long> RunsRetried = Meter.CreateCounter<long>(
        "agent.run.retried",
        "{runs}",
        "Number of durable agent runs scheduled for retry.");

    /// <summary>Number of durable agent runs suspended waiting for human input or approval.</summary>
    public static readonly Counter<long> RunsWaitingForInput = Meter.CreateCounter<long>(
        "agent.run.waiting_for_input",
        "{runs}",
        "Number of durable agent runs suspended waiting for input.");

    /// <summary>Duration of durable agent run executions in milliseconds.</summary>
    public static readonly Histogram<double> RunDuration = Meter.CreateHistogram<double>(
        "agent.run.duration_ms",
        "ms",
        "Duration of durable agent run executions.");

    /// <summary>Number of durable scheduler evaluation ticks executed.</summary>
    public static readonly Counter<long> ScheduleTicks = Meter.CreateCounter<long>(
        "agent.schedule.ticks",
        "{ticks}",
        "Number of durable scheduler ticks executed.");

    /// <summary>Number of new durable runs submitted by the scheduler.</summary>
    public static readonly Counter<long> ScheduleRunsSubmitted = Meter.CreateCounter<long>(
        "agent.schedule.submitted",
        "{runs}",
        "Number of durable runs submitted by the scheduler.");

    /// <summary>Number of duplicate scheduled occurrences deduplicated by the run backend.</summary>
    public static readonly Counter<long> ScheduleRunsDeduplicated = Meter.CreateCounter<long>(
        "agent.schedule.deduplicated",
        "{runs}",
        "Number of scheduled occurrences deduplicated by the run backend.");
}
