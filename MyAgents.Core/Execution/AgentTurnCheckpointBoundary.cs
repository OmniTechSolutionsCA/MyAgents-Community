namespace MyAgents.Core.Execution;

/// <summary>Identifies which kind of boundary produced an <see cref="AgentTurnCheckpoint"/> (RFC 0019 §5.2).</summary>
public enum AgentTurnCheckpointBoundary
{
    /// <summary>No boundary was recorded; this is what checkpoints written before 2.4.0 deserialize to.</summary>
    Unspecified = 0,

    /// <summary>An intent flush before the round's tools execute (RFC 0013); never captured for the environment.</summary>
    ToolIntent = 1,

    /// <summary>A completed tool round.</summary>
    RoundCompleted = 2,

    /// <summary>The turn suspended for human-in-the-loop approval.</summary>
    ApprovalSuspended = 3,
}
