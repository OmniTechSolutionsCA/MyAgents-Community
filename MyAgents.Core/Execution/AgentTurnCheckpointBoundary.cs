namespace MyAgents.Core.Execution;

/// <summary>
/// Which point in a turn an <see cref="AgentTurnCheckpoint"/> was written at (RFC 0019 §5.2). A checkpoint sink uses it
/// to tell a mid-round flush from a committed boundary, for example to capture an execution environment only at the
/// latter.
/// </summary>
public enum AgentTurnCheckpointBoundary
{
    /// <summary>Not recorded: the checkpoint was written before 2.3.0, or by code that does not stamp it.</summary>
    Unspecified = 0,

    /// <summary>
    /// The RFC 0013 journal flush before a round's tools run. The round is in progress, so state outside the transcript
    /// may be part-way through a tool call.
    /// </summary>
    ToolIntent = 1,

    /// <summary>A tool round completed and its results are in the transcript.</summary>
    RoundCompleted = 2,

    /// <summary>The turn suspended because a tool call needs approval.</summary>
    ApprovalSuspended = 3,
}
