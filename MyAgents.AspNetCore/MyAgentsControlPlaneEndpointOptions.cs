using Microsoft.AspNetCore.Http;

namespace MyAgents.AspNetCore;

/// <summary>
/// Tenant-isolation options for <see cref="MyAgentsControlPlaneEndpointRouteBuilderExtensions.MapMyAgentsControlPlane"/>.
/// </summary>
/// <remarks>
/// When a tenant is resolved for a request, every endpoint runs through a fail-closed
/// <see cref="MyAgents.Core.Execution.TenantScopedRunBackend"/>, so callers can only see and act on their own tenant's runs.
/// When no tenant is resolved, requests are rejected with <c>403 Forbidden</c> unless
/// <see cref="AllowUnscopedAccess"/> is enabled.
/// </remarks>
public sealed class MyAgentsControlPlaneEndpointOptions
{
    /// <summary>
    /// Resolves the calling tenant from the request, typically from an authenticated claim
    /// (for example <c>ctx =&gt; ctx.User.FindFirst("tenant_id")?.Value</c>). When unset, or when it returns
    /// <see langword="null"/> or whitespace, the ambient <see cref="MyAgents.Core.Security.IAgentTenantContextAccessor"/>
    /// tenant is used.
    /// </summary>
    public Func<HttpContext, string?>? TenantResolver { get; set; }

    /// <summary>
    /// Allows requests with no resolved tenant to operate on the unscoped backend. Intended only for trusted
    /// single-tenant or administrative hosts. Defaults to <see langword="false"/> (fail closed).
    /// </summary>
    public bool AllowUnscopedAccess { get; set; }
}
