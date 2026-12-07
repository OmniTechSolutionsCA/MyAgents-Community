namespace MyAgents.Core.Execution;

/// <summary>
/// Per-tenant admission, concurrency, and execution budget limits.
/// </summary>
/// <param name="MaxOutstandingRuns">Maximum nonterminal runs accepted for this scope; <see langword="null"/> falls back to backend defaults.</param>
/// <param name="MaxLeasedRuns">Maximum simultaneously leased runs for this scope; <see langword="null"/> falls back to backend defaults.</param>
/// <param name="DefaultBudget">Optional default <see cref="ExecutionBudget"/> for agent runs in this scope.</param>
public sealed record AgentTenantQuota(
    int? MaxOutstandingRuns = null,
    int? MaxLeasedRuns = null,
    ExecutionBudget? DefaultBudget = null)
{
    /// <summary>Validates configured quota values.</summary>
    public void Validate()
    {
        if (MaxOutstandingRuns is { } outstanding)
            ArgumentOutOfRangeException.ThrowIfLessThan(outstanding, 1);
        if (MaxLeasedRuns is { } leased)
            ArgumentOutOfRangeException.ThrowIfLessThan(leased, 1);
        DefaultBudget?.Validate();
    }
}
