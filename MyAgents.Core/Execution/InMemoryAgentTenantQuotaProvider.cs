namespace MyAgents.Core.Execution;

/// <summary>
/// In-memory <see cref="IAgentTenantQuotaProvider"/> backed by a scope-keyed dictionary with an optional default fallback.
/// </summary>
public sealed class InMemoryAgentTenantQuotaProvider : IAgentTenantQuotaProvider
{
    private readonly Dictionary<string, AgentTenantQuota> _quotas;
    private readonly AgentTenantQuota? _defaultQuota;

    /// <summary>Creates an in-memory quota provider.</summary>
    public InMemoryAgentTenantQuotaProvider(
        IReadOnlyDictionary<string, AgentTenantQuota>? quotas = null,
        AgentTenantQuota? defaultQuota = null)
    {
        defaultQuota?.Validate();
        _defaultQuota = defaultQuota;
        _quotas = new Dictionary<string, AgentTenantQuota>(StringComparer.Ordinal);
        if (quotas is not null)
        {
            foreach (var (scopeKey, quota) in quotas)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
                ArgumentNullException.ThrowIfNull(quota);
                quota.Validate();
                _quotas[scopeKey] = quota;
            }
        }
    }

    /// <inheritdoc />
    public ValueTask<AgentTenantQuota?> GetQuotaAsync(
        string scopeKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        return ValueTask.FromResult(_quotas.TryGetValue(scopeKey, out var quota) ? quota : _defaultQuota);
    }
}
