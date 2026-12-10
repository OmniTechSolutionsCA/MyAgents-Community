namespace MyAgents.Core.Execution;

/// <summary>Lifecycle of one tool call inside the turn journal.</summary>
public enum AgentTurnJournalState
{
    /// <summary>The call was about to execute. A crash here means the side effect may or may not have happened.</summary>
    Started,

    /// <summary>The call completed and its result is recorded. A resume reuses it instead of invoking the tool again.</summary>
    Completed,
}

/// <summary>
/// One journal entry for a tool call inside an <see cref="AgentTurnCheckpoint"/>. The journal is what lets a resumed turn
/// answer "did this call already happen?" without asking the tool (RFC 0013).
/// </summary>
/// <param name="CallId">Model-assigned call identifier, stable within the checkpointed transcript.</param>
/// <param name="Name">Registered tool name.</param>
/// <param name="ArgumentsJson">JSON arguments the call was made with.</param>
/// <param name="OperationId">
/// Idempotency key recorded before the call executed. A retried call reuses this value, so an external system can
/// deduplicate the side effect even though the model may have assigned a different call ID on replay.
/// </param>
/// <param name="State">Whether the call had started or completed when the checkpoint was written.</param>
/// <param name="ResultText">Serialized result, when <paramref name="State"/> is <see cref="AgentTurnJournalState.Completed"/>.</param>
/// <param name="ContentParts">Structured multimodal result, when the tool returned content parts.</param>
public sealed record AgentTurnJournalEntry(
    string CallId,
    string Name,
    string ArgumentsJson,
    string OperationId,
    AgentTurnJournalState State,
    string? ResultText = null,
    IReadOnlyList<AgentContent>? ContentParts = null);
