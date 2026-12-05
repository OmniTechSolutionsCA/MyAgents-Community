namespace MyAgents.Core.Execution;

/// <summary>
/// Serializable, provider-neutral snapshot of an in-progress conversational turn
/// captured at a tool-round boundary or when suspended for human-in-the-loop approval.
/// </summary>
/// <param name="Version">Schema version of this checkpoint payload (currently <c>1</c>).</param>
/// <param name="CompletedRounds">Number of tool rounds already completed and committed.</param>
/// <param name="Transcript">Accumulated message transcript up to this checkpoint boundary.</param>
/// <param name="PendingApproval">
/// Optional pending tool approval when the turn suspended on <see cref="ToolApprovalRequiredException"/>.
/// </param>
/// <param name="PendingToolCallId">
/// Tool call identifier associated with <paramref name="PendingApproval"/>, when suspended.
/// </param>
public sealed record AgentTurnCheckpoint(
    int Version,
    int CompletedRounds,
    IReadOnlyList<AgentTurnCheckpointMessage> Transcript,
    PendingToolApproval? PendingApproval = null,
    string? PendingToolCallId = null);
