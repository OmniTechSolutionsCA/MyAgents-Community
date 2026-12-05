namespace MyAgents.Core.Execution;

/// <summary>
/// Provider-neutral transcript entry stored inside an <see cref="AgentTurnCheckpoint"/>.
/// Preserves text, tool calls, and tool results across durable restarts without coupling
/// <c>MyAgents.Core</c> to a specific chat provider type.
/// </summary>
/// <param name="Role">Message role (e.g., <c>"system"</c>, <c>"user"</c>, <c>"assistant"</c>, <c>"tool"</c>).</param>
/// <param name="Text">Optional text content of the message.</param>
/// <param name="ToolCalls">Optional tool calls requested by the assistant in this message.</param>
/// <param name="ToolResults">Optional tool results returned in this message.</param>
public sealed record AgentTurnCheckpointMessage(
    string Role,
    string? Text = null,
    IReadOnlyList<AgentTurnCheckpointToolCall>? ToolCalls = null,
    IReadOnlyList<AgentTurnCheckpointToolResult>? ToolResults = null);

/// <summary>
/// Represents a single tool call requested by the model inside a checkpointed message.
/// </summary>
/// <param name="CallId">Model-assigned call identifier.</param>
/// <param name="Name">Registered tool name.</param>
/// <param name="ArgumentsJson">JSON-encoded tool arguments.</param>
public sealed record AgentTurnCheckpointToolCall(
    string CallId,
    string Name,
    string ArgumentsJson);

/// <summary>
/// Represents a single tool execution result inside a checkpointed message.
/// </summary>
/// <param name="CallId">Model-assigned call identifier matching the originating tool call.</param>
/// <param name="ResultText">Serialized text or JSON payload returned by the tool.</param>
/// <param name="ContentParts">
/// Optional structured multimodal content parts returned by an <see cref="IContentTool"/>.
/// When present, <paramref name="ResultText"/> holds a text summary and <paramref name="ContentParts"/>
/// preserves the full multimodal payload across durable checkpoints.
/// </param>
public sealed record AgentTurnCheckpointToolResult(
    string CallId,
    string? ResultText,
    IReadOnlyList<AgentContent>? ContentParts = null);
