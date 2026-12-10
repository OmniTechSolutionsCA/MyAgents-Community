namespace MyAgents.Core.Execution;

/// <summary>
/// The idempotency rule every <see cref="IAgentRunBackend"/> applies on submit. A key deduplicates within its
/// <see cref="AgentRunRequest.ScopeKey"/> only. A repeat submission with the same key returns the existing run when it
/// is the same request, and is rejected with <see cref="AgentRunIdempotencyConflictException"/> when it is not.
/// </summary>
public static class AgentRunIdempotency
{
    /// <summary>
    /// True when <paramref name="requested"/> is the same logical request as <paramref name="existing"/>: equal
    /// <see cref="AgentRunRequest.HandlerId"/>, <see cref="AgentRunRequest.InputJson"/>,
    /// <see cref="AgentRunRequest.ScopeKey"/>, <see cref="AgentRunRequest.BatchId"/> and
    /// <see cref="AgentRunRequest.CaseId"/>, compared ordinally. <c>InputJson</c> is compared as exact text, so
    /// differently formatted JSON is a different request. <see cref="AgentRunRequest.Deadline"/> and
    /// <see cref="AgentRunRequest.MaxAttempts"/> are scheduling settings and are not compared.
    /// </summary>
    public static bool IsSameRequest(AgentRunRequest existing, AgentRunRequest requested)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(requested);
        return string.Equals(existing.HandlerId, requested.HandlerId, StringComparison.Ordinal) &&
            string.Equals(existing.InputJson, requested.InputJson, StringComparison.Ordinal) &&
            string.Equals(existing.ScopeKey, requested.ScopeKey, StringComparison.Ordinal) &&
            string.Equals(existing.BatchId, requested.BatchId, StringComparison.Ordinal) &&
            string.Equals(existing.CaseId, requested.CaseId, StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns the deduplicated submission for <paramref name="existingRunId"/>, or throws
    /// <see cref="AgentRunIdempotencyConflictException"/> when <paramref name="requested"/> is a different request.
    /// </summary>
    public static AgentRunSubmission Deduplicate(string existingRunId, AgentRunRequest existing, AgentRunRequest requested)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(existingRunId);
        if (!IsSameRequest(existing, requested))
            throw new AgentRunIdempotencyConflictException(requested.ScopeKey, requested.IdempotencyKey!, existingRunId);

        return new AgentRunSubmission(existingRunId, WasDeduplicated: true);
    }
}
