namespace MyAgents.Core.Execution;

/// <summary>One run replayed by <see cref="IAgentRunControlPlane.ReplayBatchAsync"/>.</summary>
/// <param name="SourceRunId">The terminal run that was replayed.</param>
/// <param name="Submission">The replay submission (deduplicated when the source had already been replayed).</param>
public sealed record AgentRunReplayedRun(string SourceRunId, AgentRunSubmission Submission);
