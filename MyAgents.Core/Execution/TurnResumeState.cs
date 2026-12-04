namespace MyAgents.Core.Execution;

/// <summary>
/// Optional per-turn capability registered in <see cref="AgentTurnContext.Capabilities"/> to resume
/// a conversational turn from a previously persisted <see cref="AgentTurnCheckpoint"/>.
/// </summary>
/// <param name="Checkpoint">The persisted mid-turn checkpoint to hydrate from.</param>
/// <param name="ApprovalDecision">
/// Optional human-in-the-loop decision when resuming a turn suspended on
/// <see cref="ToolApprovalRequiredException"/>.
/// </param>
public sealed record TurnResumeState(
    AgentTurnCheckpoint Checkpoint,
    ToolApprovalDecision? ApprovalDecision = null);
