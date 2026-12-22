using System.Text.Json.Serialization;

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
/// <param name="PromptTokens">Prompt (input) tokens consumed before this boundary, when reported by the model.</param>
/// <param name="CompletionTokens">Completion (output) tokens consumed before this boundary, when reported.</param>
/// <param name="ToolCallCount">Tool calls executed before this boundary.</param>
/// <param name="Journal">
/// Tool calls this turn has started or completed since the previous boundary (RFC 0013). Empty for checkpoints written
/// before 2.1.0, which is exactly the behaviour those checkpoints had.
/// </param>
/// <remarks>
/// The token and tool-call counters carry the turn's budget consumption across a suspension, so a turn resumed after
/// approval continues from its earlier spend instead of starting again (RFC 0011 W2/D5). Older checkpoints without them
/// deserialize to zero.
/// </remarks>
[method: JsonConstructor]
public sealed record AgentTurnCheckpoint(
    int Version,
    int CompletedRounds,
    IReadOnlyList<AgentTurnCheckpointMessage> Transcript,
    PendingToolApproval? PendingApproval = null,
    string? PendingToolCallId = null,
    long? PromptTokens = null,
    long? CompletionTokens = null,
    int ToolCallCount = 0,
    IReadOnlyList<AgentTurnJournalEntry>? Journal = null)
{
    /// <summary>
    /// Call identifiers whose tool results were already reduced by <c>ToolOutputBudget</c> before this checkpoint,
    /// so a resumed turn does not reduce them a second time (RFC 0016).
    /// </summary>
    public IReadOnlyList<string>? ReducedToolCallIds { get; init; }

    /// <summary>
    /// The boundary kind that produced this checkpoint (RFC 0019 §5.2). Older checkpoints deserialize to
    /// <see cref="AgentTurnCheckpointBoundary.Unspecified"/>.
    /// </summary>
    public AgentTurnCheckpointBoundary Boundary { get; init; }

    /// <summary>
    /// The environment checkpoint this agent checkpoint pairs with (RFC 0019 §5.2), or null when no environment
    /// state is referenced.
    /// </summary>
    public string? EnvironmentCheckpointId { get; init; }

    /// <summary>
    /// Creates a checkpoint with the pre-2.0 shape, so assemblies compiled against 1.6.0 keep working. The budget
    /// counters start at zero, which is what a checkpoint written before they existed means.
    /// </summary>
    public AgentTurnCheckpoint(
        int version,
        int completedRounds,
        IReadOnlyList<AgentTurnCheckpointMessage> transcript,
        PendingToolApproval? pendingApproval,
        string? pendingToolCallId)
        : this(version, completedRounds, transcript, pendingApproval, pendingToolCallId,
            PromptTokens: null, CompletionTokens: null, ToolCallCount: 0, Journal: null)
    {
    }

    /// <summary>
    /// Creates a checkpoint with the 2.0.0 shape, so assemblies compiled against 2.0.0 keep working now that the journal
    /// was added. Package validation fails the build without it (CP0002), which is the point of the baseline.
    /// </summary>
    public AgentTurnCheckpoint(
        int version,
        int completedRounds,
        IReadOnlyList<AgentTurnCheckpointMessage> transcript,
        PendingToolApproval? pendingApproval,
        string? pendingToolCallId,
        long? promptTokens,
        long? completionTokens,
        int toolCallCount)
        : this(version, completedRounds, transcript, pendingApproval, pendingToolCallId,
            promptTokens, completionTokens, toolCallCount, Journal: null)
    {
    }

    /// <summary>Deconstructs the 2.0.0 shape for callers that wrote positional deconstruction against 2.0.0.</summary>
    public void Deconstruct(
        out int version,
        out int completedRounds,
        out IReadOnlyList<AgentTurnCheckpointMessage> transcript,
        out PendingToolApproval? pendingApproval,
        out string? pendingToolCallId,
        out long? promptTokens,
        out long? completionTokens,
        out int toolCallCount)
    {
        version = Version;
        completedRounds = CompletedRounds;
        transcript = Transcript;
        pendingApproval = PendingApproval;
        pendingToolCallId = PendingToolCallId;
        promptTokens = PromptTokens;
        completionTokens = CompletionTokens;
        toolCallCount = ToolCallCount;
    }

    /// <summary>Deconstructs the pre-2.0 shape for callers that wrote positional deconstruction against 1.6.0.</summary>
    public void Deconstruct(
        out int version,
        out int completedRounds,
        out IReadOnlyList<AgentTurnCheckpointMessage> transcript,
        out PendingToolApproval? pendingApproval,
        out string? pendingToolCallId)
    {
        version = Version;
        completedRounds = CompletedRounds;
        transcript = Transcript;
        pendingApproval = PendingApproval;
        pendingToolCallId = PendingToolCallId;
    }
}
