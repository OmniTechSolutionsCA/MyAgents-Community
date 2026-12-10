namespace MyAgents.Core.Execution;

/// <summary>
/// Raised when an <see cref="AgentRunRequest.IdempotencyKey"/> already identifies a run in the same scope, but the new
/// submission is a different request (see <see cref="AgentRunIdempotency.IsSameRequest"/>). Returning the existing run
/// would silently drop the new work, so the submission is rejected instead.
/// </summary>
/// <remarks>
/// Derives from <see cref="InvalidOperationException"/>, which backends threw for this case before 1.7.0, so existing
/// handlers keep catching it.
/// </remarks>
public sealed class AgentRunIdempotencyConflictException : InvalidOperationException
{
    /// <summary>Scope the key belongs to, or null for the unscoped partition.</summary>
    public string? ScopeKey { get; }

    /// <summary>The reused idempotency key.</summary>
    public string IdempotencyKey { get; }

    /// <summary>The run that already holds the key.</summary>
    public string ExistingRunId { get; }

    /// <summary>Creates a conflict for a key that already identifies a different request.</summary>
    public AgentRunIdempotencyConflictException(string? scopeKey, string idempotencyKey, string existingRunId)
        : base($"The idempotency key '{idempotencyKey}' is already associated with a different run request in scope '{scopeKey ?? "<default>"}'.")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(existingRunId);
        ScopeKey = scopeKey;
        IdempotencyKey = idempotencyKey;
        ExistingRunId = existingRunId;
    }
}
