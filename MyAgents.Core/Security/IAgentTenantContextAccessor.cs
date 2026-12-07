namespace MyAgents.Core.Security;

/// <summary>
/// Provides ambient access to the active <see cref="AgentTenantContext"/> across async execution flows.
/// </summary>
public interface IAgentTenantContextAccessor
{
    /// <summary>The active tenant context for the current async flow, or <see langword="null"/> if none is active.</summary>
    AgentTenantContext? Current { get; }

    /// <summary>
    /// Enters a scoped tenant context for the current async flow and returns a disposable that restores the previous context.
    /// </summary>
    IDisposable BeginScope(AgentTenantContext? tenant);
}
