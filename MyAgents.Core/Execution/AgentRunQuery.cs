namespace MyAgents.Core.Execution;

/// <summary>
/// Filter criteria for listing durable agent runs via <see cref="IAgentRunControlPlane"/>.
/// </summary>
/// <remarks>
/// Results are ordered by <see cref="AgentRunRecord.CreatedAt"/> descending, then
/// <see cref="AgentRunRecord.RunId"/> descending. To page losslessly, pass the
/// <see cref="AgentRunRecord.CreatedAt"/> and <see cref="AgentRunRecord.RunId"/> of the last record of the
/// previous page as <paramref name="CreatedBefore"/> and <paramref name="CreatedBeforeRunId"/>.
/// </remarks>
/// <param name="ScopeKey">Optional tenant/scope filter.</param>
/// <param name="HandlerId">Optional handler ID filter.</param>
/// <param name="Status">Optional run status filter.</param>
/// <param name="Limit">Maximum number of runs to return (1 to <see cref="MaxLimit"/>).</param>
/// <param name="CreatedBefore">
/// Optional cursor timestamp. On its own it is an exclusive upper bound on <see cref="AgentRunRecord.CreatedAt"/>.
/// </param>
/// <param name="CreatedBeforeRunId">
/// Optional keyset tie-breaker used together with <paramref name="CreatedBefore"/>: runs created exactly at
/// <paramref name="CreatedBefore"/> are included when their <see cref="AgentRunRecord.RunId"/> sorts before this value.
/// </param>
public sealed record AgentRunQuery(
    string? ScopeKey = null,
    string? HandlerId = null,
    AgentRunStatus? Status = null,
    int Limit = 100,
    DateTimeOffset? CreatedBefore = null,
    string? CreatedBeforeRunId = null)
{
    /// <summary>The largest accepted <see cref="Limit"/>; larger pages must be fetched with the keyset cursor.</summary>
    public const int MaxLimit = 1000;

    /// <summary>Validates query parameters.</summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(Limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Limit, MaxLimit);
        if (CreatedBeforeRunId is not null && CreatedBefore is null)
        {
            throw new ArgumentException(
                $"{nameof(CreatedBeforeRunId)} requires {nameof(CreatedBefore)}; pass both values from the last record of the previous page.",
                nameof(CreatedBeforeRunId));
        }
    }
}
