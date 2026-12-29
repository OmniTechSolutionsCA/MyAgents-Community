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
    /// Idempotently replays a terminal <see cref="AgentRunStatus.Failed"/>, <see cref="AgentRunStatus.Cancelled"/>,
    /// or <see cref="AgentRunStatus.DeadlineExceeded"/> run by submitting <see cref="AgentRunReplay.CreateRequest"/>
    /// (same payload and scope, idempotency key <c>replay:{runId}</c>). Replaying the same run again returns the existing
    /// replay with <see cref="AgentRunSubmission.WasDeduplicated"/> set. To retry a replay that itself failed, replay the
    /// replay run.
    /// Returns <see langword="null"/> if the run does not exist or is not in a replayable terminal state.
    /// Throws <see cref="ArgumentException"/> before submission when the source has a nonpositive deadline window.
    /// </summary>
    ValueTask<AgentRunSubmission?> ReplayAsync(
        string runId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Idempotently replays up to <see cref="AgentRunQuery.Limit"/> replayable runs matching <paramref name="filter"/>,
    /// newest first. Non-replayable runs are skipped before the limit applies. When the result's
    /// <see cref="AgentRunReplayBatchResult.NextPage"/> is not <see langword="null"/>, call again with it to continue.
    /// Admission rejection stops the batch and is reported in <see cref="AgentRunReplayBatchResult.AdmissionRejection"/>
    /// instead of being thrown, so already-replayed runs are never lost. An invalid source deadline window throws
    /// <see cref="ArgumentException"/> before that source is submitted; earlier idempotent replays remain safe to retry.
    /// </summary>
    /// <remarks>Implementations should delegate to <see cref="AgentRunReplay.ReplayBatchAsync"/>.</remarks>
    ValueTask<AgentRunReplayBatchResult> ReplayBatchAsync(
        AgentRunQuery filter,
        CancellationToken cancellationToken = default);
}
