using System.Text;
using MyAgents.Core.Security;

namespace MyAgents.Core.Memory;

/// <summary>
/// Decorator over <see cref="IMemoryStore"/> that transparently partitions every namespace
/// under a case-folding-safe <c>tenant:{hexTenantId}:{namespace}</c> prefix to prevent cross-tenant memory access.
/// </summary>
public sealed class TenantScopedMemoryStore : IMemoryStore, IMemoryStoreChangeNotifier
{
    private readonly IMemoryStore _inner;
    private readonly string _namespacePrefix;

    /// <summary>The tenant identifier enforced by this decorator.</summary>
    public string TenantId { get; }

    /// <summary>Wraps an <see cref="IMemoryStore"/> with namespace isolation for <paramref name="tenantId"/>.</summary>
    public TenantScopedMemoryStore(IMemoryStore inner, string tenantId)
        : this(inner, new AgentTenantContext(tenantId))
    {
    }

    /// <summary>Wraps an <see cref="IMemoryStore"/> with namespace isolation for <paramref name="tenantContext"/>.</summary>
    public TenantScopedMemoryStore(IMemoryStore inner, AgentTenantContext tenantContext)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        ArgumentNullException.ThrowIfNull(tenantContext);
        TenantId = tenantContext.TenantId;
        // Lowercase UTF-8 hex keeps case-variant tenant IDs distinct even on case-insensitive stores.
        _namespacePrefix = $"tenant:{Convert.ToHexStringLower(Encoding.UTF8.GetBytes(TenantId))}:";
    }

    /// <inheritdoc />
    public async ValueTask<MemoryEntry?> GetAsync(
        string ns,
        string key,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var entry = await _inner.GetAsync(ScopeNamespace(ns), key, cancellationToken).ConfigureAwait(false);
        return entry is null ? null : entry with { Namespace = ns };
    }

    /// <inheritdoc />
    public ValueTask SetAsync(
        MemoryEntry entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Key);
        return _inner.SetAsync(entry with { Namespace = ScopeNamespace(entry.Namespace) }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask DeleteAsync(
        string ns,
        string key,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return _inner.DeleteAsync(ScopeNamespace(ns), key, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<MemoryEntry>> SearchAsync(
        string ns,
        string? query = null,
        int maxResults = 10,
        CancellationToken cancellationToken = default)
    {
        var results = await _inner.SearchAsync(ScopeNamespace(ns), query, maxResults, cancellationToken).ConfigureAwait(false);
        return results.Select(e => e with { Namespace = ns }).ToArray();
    }

    /// <inheritdoc />
    public ValueTask ClearAsync(
        string ns,
        CancellationToken cancellationToken = default)
        => _inner.ClearAsync(ScopeNamespace(ns), cancellationToken);

    /// <inheritdoc />
    public IDisposable Subscribe(Action<MemoryStoreChangedEvent> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);

        if (_inner is not IMemoryStoreChangeNotifier notifier)
            return NoOpSubscription.Instance;

        return notifier.Subscribe(e =>
        {
            if (!e.Namespace.StartsWith(_namespacePrefix, StringComparison.Ordinal))
                return;

            var unscopedNamespace = e.Namespace[_namespacePrefix.Length..];
            var unscopedEntry = e.Entry is null
                ? null
                : e.Entry with { Namespace = unscopedNamespace };

            listener(e with
            {
                Namespace = unscopedNamespace,
                Entry = unscopedEntry,
            });
        });
    }

    private string ScopeNamespace(string ns)
    {
        // Validate before prefixing: a blank or null namespace would otherwise become
        // "tenant:{hexTenantId}:{ns}", which the inner store's own check would accept.
        ArgumentException.ThrowIfNullOrWhiteSpace(ns);
        return string.Concat(_namespacePrefix, ns);
    }

    private sealed class NoOpSubscription : IDisposable
    {
        public static readonly NoOpSubscription Instance = new();

        public void Dispose()
        {
        }
    }
}
