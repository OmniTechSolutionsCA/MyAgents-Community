using MyAgents.Core.Execution;

namespace MyAgents.Community.LoadTests;

/// <summary>
/// The load handler: no model, no tools, no I/O. It exists so the suite measures the framework's queue, lease and
/// lifecycle cost rather than a provider's latency, and it counts how often it ran so at-least-once delivery is
/// measured instead of assumed.
/// </summary>
internal sealed class LoadRunHandler : IAgentRunHandler
{
    private long _executions;
    private long _completions;

    public string HandlerId => "load-noop";

    /// <summary>How many times a handler body started, including replays after a lost lease.</summary>
    public long Executions => Interlocked.Read(ref _executions);

    /// <summary>How many handler bodies ran to completion.</summary>
    public long Completions => Interlocked.Read(ref _completions);

    /// <summary>Optional work per run, used by the soak to hold the worker busy.</summary>
    public TimeSpan Work { get; init; }

    public async ValueTask<AgentRunHandlerResult> ExecuteAsync(
        AgentRunContext context,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _executions);
        if (Work > TimeSpan.Zero)
            await Task.Delay(Work, cancellationToken).ConfigureAwait(false);

        Interlocked.Increment(ref _completions);
        return AgentRunHandlerResult.Completed("{\"ok\":true}");
    }
}
