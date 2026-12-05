namespace MyAgents.Core.Execution;

/// <summary>
/// Controls how <see cref="IAgentScheduleStore"/>-backed schedulers handle occurrences
/// that were missed while the scheduler was stopped or paused.
/// </summary>
public enum MissedOccurrencePolicy
{
    /// <summary>
    /// Discard all missed occurrences outside the scheduler's grace window and advance
    /// directly to the next future occurrence.
    /// </summary>
    Skip = 0,

    /// <summary>
    /// Submit at most one run for the most recent missed occurrence, then advance
    /// to the next future occurrence.
    /// </summary>
    CatchUpOne = 1,

    /// <summary>
    /// Submit one run per missed occurrence in chronological order, bounded by the
    /// scheduler's configured maximum catch-up limit.
    /// </summary>
    CatchUpAll = 2
}
