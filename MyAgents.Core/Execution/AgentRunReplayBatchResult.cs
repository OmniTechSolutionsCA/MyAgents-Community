namespace MyAgents.Core.Execution;

/// <summary>Outcome of <see cref="IAgentRunControlPlane.ReplayBatchAsync"/>.</summary>
/// <param name="Replayed">
/// Runs replayed by this call, newest source first. Entries whose <see cref="AgentRunSubmission.WasDeduplicated"/> is
/// <see langword="true"/> were already replayed by an earlier call; no new run was created for them.
/// </param>
/// <param name="NextPage">
/// <see langword="null"/> when the filter is exhausted. Otherwise, the same filter positioned after the last examined run;
/// pass it to <see cref="IAgentRunControlPlane.ReplayBatchAsync"/> to continue.
/// </param>
/// <param name="AdmissionRejection">
/// When not <see langword="null"/>, the batch stopped early because the scope's admission limit rejected a replay.
/// <paramref name="NextPage"/> then includes the rejected run, so calling again once capacity frees up resumes there.
/// </param>
public sealed record AgentRunReplayBatchResult(
    IReadOnlyList<AgentRunReplayedRun> Replayed,
    AgentRunQuery? NextPage,
    string? AdmissionRejection = null);
