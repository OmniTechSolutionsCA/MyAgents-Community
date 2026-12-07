namespace MyAgents.Core.Execution;

/// <summary>
/// Resolves per-scope <see cref="AgentTenantQuota"/> overrides for multi-tenant run backends.
/// </summary>
public interface IAgentTenantQuotaProvider
{
    /// <summary>
    /// Returns the quota for <paramref name="scopeKey"/>, or <see langword="null"/> to use backend defaults.
    /// </summary>
    ValueTask<AgentTenantQuota?> GetQuotaAsync(
        string scopeKey,
        CancellationToken cancellationToken = default);
}
