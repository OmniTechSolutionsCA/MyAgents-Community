namespace MyAgents.Core.Security;

/// <summary>
/// Default <see cref="IAgentTenantContextAccessor"/> backed by <see cref="AsyncLocal{T}"/> with nested scope restoration.
/// </summary>
public sealed class AsyncLocalAgentTenantContextAccessor : IAgentTenantContextAccessor
{
    private readonly AsyncLocal<ScopeHolder?> _current = new();

    /// <inheritdoc />
    public AgentTenantContext? Current => _current.Value?.Tenant;

    /// <inheritdoc />
    public IDisposable BeginScope(AgentTenantContext? tenant)
    {
        var previous = _current.Value;
        var next = new ScopeHolder(tenant);
        _current.Value = next;
        return new ScopeDisposable(_current, previous);
    }

    private sealed class ScopeHolder(AgentTenantContext? tenant)
    {
        public AgentTenantContext? Tenant { get; } = tenant;
    }

    private sealed class ScopeDisposable(AsyncLocal<ScopeHolder?> current, ScopeHolder? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            current.Value = previous;
        }
    }
}
