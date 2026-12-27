using System.Text.Json;
using MyAgents.Core.Execution;

namespace MyAgents.Runtime.Chat;

/// <summary>
/// Semantic validation for a persisted turn checkpoint before it is resumed. Payload version checks happen first in
/// <see cref="TurnCheckpointPayloadVersion.EnsureReadable"/>; this validator rejects structurally invalid persisted
/// state before it can reach the model or a tool.
/// </summary>
internal static class TurnCheckpointValidator
{
    public static void Validate(AgentTurnCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        if (checkpoint.Transcript is null)
            throw Invalid("the transcript is missing");
        if (checkpoint.CompletedRounds < 0)
            throw Invalid($"CompletedRounds ({checkpoint.CompletedRounds}) must not be negative");
        if (checkpoint.PromptTokens is < 0)
            throw Invalid($"PromptTokens ({checkpoint.PromptTokens}) must not be negative");
        if (checkpoint.CompletionTokens is < 0)
            throw Invalid($"CompletionTokens ({checkpoint.CompletionTokens}) must not be negative");
        if (checkpoint.ToolCallCount < 0)
            throw Invalid($"ToolCallCount ({checkpoint.ToolCallCount}) must not be negative");

        foreach (var message in checkpoint.Transcript)
        {
            if (message is null)
                throw Invalid("the transcript contains a null message");
            if (string.IsNullOrWhiteSpace(message.Role))
                throw Invalid("a transcript message has an empty role");

            if (message.ToolCalls is { } toolCalls)
            {
                foreach (var call in toolCalls)
                {
                    if (call is null)
                        throw Invalid("the transcript contains a null tool call");
                    if (string.IsNullOrWhiteSpace(call.CallId))
                        throw Invalid("a transcript tool call has an empty call id");
                    if (string.IsNullOrWhiteSpace(call.Name))
                        throw Invalid($"tool call '{call.CallId}' has an empty tool name");
                    ValidateArgumentsJson(call.ArgumentsJson, $"tool call '{call.CallId}'");
                }
            }

            if (message.ToolResults is { } toolResults)
            {
                foreach (var result in toolResults)
                {
                    if (result is null)
                        throw Invalid("the transcript contains a null tool result");
                    if (string.IsNullOrWhiteSpace(result.CallId))
                        throw Invalid("a transcript tool result has an empty call id");
                }
            }
        }

        if (checkpoint.PendingApproval is { } pending)
        {
            if (pending.Request is null)
                throw Invalid("the pending approval is missing its request");
            if (string.IsNullOrWhiteSpace(pending.Request.ToolName))
                throw Invalid("the pending approval request is missing its tool name");
            ValidateArgumentsJson(pending.Request.ArgumentsJson, "the pending approval request");

            // The resume path uses PendingToolCallId, then the request call id, then the approval id. Validate only
            // that this resolution produces an identity; the persisted decision marker and other unrelated fields
            // are not consulted when a TurnResumeState supplies the actual decision.
            if (checkpoint.PendingToolCallId is null &&
                pending.Request.CallId is null &&
                string.IsNullOrWhiteSpace(pending.ApprovalId))
            {
                throw Invalid("the pending approval has no tool call identity");
            }
        }

        if (checkpoint.Journal is { } journal)
        {
            var seenCallIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in journal)
            {
                if (entry is null)
                    throw Invalid("the tool journal contains a null entry");
                if (string.IsNullOrWhiteSpace(entry.CallId))
                    throw Invalid("a tool journal entry has an empty call id");
                if (!seenCallIds.Add(entry.CallId))
                    throw Invalid($"the tool journal contains duplicate call id '{entry.CallId}'");
                if (!IsValidOperationId(entry.OperationId))
                    throw Invalid($"tool journal entry '{entry.CallId}' has an invalid operation id");
                if (entry.State is not (AgentTurnJournalState.Started or AgentTurnJournalState.Completed))
                    throw Invalid($"tool journal entry '{entry.CallId}' has an unsupported state value");
                if (entry.ContentParts is { } parts && parts.Any(static part => part is null))
                    throw Invalid($"tool journal entry '{entry.CallId}' contains a null content part");
            }
        }
    }

    internal static bool IsValidOperationId(string? value)
        // Operation ids are opaque idempotency keys. Runtime-generated ids may contain characters from the session
        // id, so only whitespace-only/empty values are rejected.
        => !string.IsNullOrWhiteSpace(value);

    private static void ValidateArgumentsJson(string? argumentsJson, string subject)
    {
        // The runtime treats missing/blank arguments as an empty argument object.
        if (string.IsNullOrWhiteSpace(argumentsJson))
            return;

        try
        {
            using var _ = JsonDocument.Parse(argumentsJson);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                $"The turn checkpoint is invalid and cannot be resumed: {subject} has invalid arguments JSON.",
                exception);
        }
    }

    private static InvalidOperationException Invalid(string reason)
        => new($"The turn checkpoint is invalid and cannot be resumed: {reason}.");
}
