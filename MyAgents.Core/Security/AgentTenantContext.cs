namespace MyAgents.Core.Security;

/// <summary>
/// Validated tenant identity used to isolate durable runs, schedules, and memory across tenants.
/// </summary>
public sealed record AgentTenantContext
{
    /// <summary>Stable, non-empty tenant identifier (must not contain <c>':'</c>).</summary>
    public string TenantId { get; }

    /// <summary>Creates a validated tenant context.</summary>
    public AgentTenantContext(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (tenantId.Contains(':', StringComparison.Ordinal))
            throw new ArgumentException("TenantId must not contain ':'.", nameof(tenantId));

        TenantId = tenantId;
    }
}
