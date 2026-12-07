namespace MyAgents.Core.Execution;

/// <summary>
/// Filter criteria for listing durable agent runs via <see cref="IAgentRunControlPlane"/>.
/// </summary>
/// <param name="ScopeKey">Optional tenant/scope filter.</param>
/// <param name="HandlerId">Optional handler ID filter.</param>
/// <param name="Status">Optional run status filter.</param>
/// <param name="Limit">Maximum number of runs to return (must be at least 1).</param>
/// <param name="CreatedBefore">Optional exclusive upper bound on <see cref="AgentRunRecord.CreatedAt"/> for cursor pagination.</param>
public sealed record AgentRunQuery(
    string? ScopeKey = null,
    string? HandlerId = null,
    AgentRunStatus? Status = null,
    int Limit = 100,
    DateTimeOffset? CreatedBefore = null)
{
    /// <summary>Validates query parameters.</summary>
    public void Validate() => ArgumentOutOfRangeException.ThrowIfLessThan(Limit, 1);
}
