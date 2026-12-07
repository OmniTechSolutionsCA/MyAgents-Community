namespace MyAgents.Core.Execution;

/// <summary>
/// Optional control-plane surface for inspecting durable runs, observing per-scope queue depths,
/// and replaying terminal failed/cancelled/deadline-exceeded runs.
/// </summary>
public interface IAgentRunControlPlane
{
    /// <summary>Lists durable runs matching <paramref name="query"/>, ordered newest-first.</summary>
    ValueTask<IReadOnlyList<AgentRunRecord>> ListRunsAsync(
        AgentRunQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>Returns aggregate queue depth counts per scope (or for a single <paramref name="scopeKey"/> when specified).</summary>
    ValueTask<IReadOnlyList<AgentScopeQueueDepth>> GetQueueDepthsAsync(
        string? scopeKey = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replays a terminal <see cref="AgentRunStatus.Failed"/>, <see cref="AgentRunStatus.Cancelled"/>,
    /// or <see cref="AgentRunStatus.DeadlineExceeded"/> run by submitting a new queued run with the same payload and scope.
    /// Returns <see langword="null"/> if the run does not exist or is not in a replayable terminal failure state.
    /// </summary>
    ValueTask<AgentRunSubmission?> ReplayAsync(
        string runId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replays all replayable terminal (<see cref="AgentRunStatus.Failed"/>, <see cref="AgentRunStatus.Cancelled"/>,
    /// or <see cref="AgentRunStatus.DeadlineExceeded"/>) runs matching <paramref name="filter"/> up to <see cref="AgentRunQuery.Limit"/>.
    /// </summary>
    ValueTask<IReadOnlyList<AgentRunSubmission>> ReplayBatchAsync(
        AgentRunQuery filter,
        CancellationToken cancellationToken = default);
}
