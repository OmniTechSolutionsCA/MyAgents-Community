using MyAgents.Core.Security;

namespace MyAgents.Core.Execution;

/// <summary>
/// Fail-closed decorator over <see cref="IAgentScheduleStore"/> that isolates schedules
/// by <see cref="AgentScheduleDefinition.ScopeKey"/>.
/// </summary>
public sealed class TenantScopedScheduleStore : IAgentScheduleStore
{
    private readonly IAgentScheduleStore _inner;

    /// <summary>The tenant identifier enforced by this decorator.</summary>
    public string TenantId { get; }

    /// <summary>Wraps an <see cref="IAgentScheduleStore"/> with fail-closed isolation for <paramref name="tenantId"/>.</summary>
    public TenantScopedScheduleStore(IAgentScheduleStore inner, string tenantId)
        : this(inner, new AgentTenantContext(tenantId))
    {
    }

    /// <summary>Wraps an <see cref="IAgentScheduleStore"/> with fail-closed isolation for <paramref name="tenantContext"/>.</summary>
    public TenantScopedScheduleStore(IAgentScheduleStore inner, AgentTenantContext tenantContext)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        ArgumentNullException.ThrowIfNull(tenantContext);
        TenantId = tenantContext.TenantId;
    }

    /// <inheritdoc />
    public async ValueTask<AgentScheduleRecord> UpsertAsync(
        AgentScheduleDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.ScopeKey is not null && !string.Equals(definition.ScopeKey, TenantId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(
                $"Schedule ScopeKey '{definition.ScopeKey}' does not match tenant '{TenantId}'.");
        }

        var existing = await _inner.GetAsync(definition.ScheduleId, cancellationToken).ConfigureAwait(false);
        if (existing is not null &&
            !string.Equals(existing.Definition.ScopeKey, TenantId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(
                $"Schedule '{definition.ScheduleId}' is owned by a different tenant.");
        }

        var scoped = definition.ScopeKey is null ? definition with { ScopeKey = TenantId } : definition;
        return await _inner.UpsertAsync(scoped, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<AgentScheduleRecord?> GetAsync(
        string scheduleId,
        CancellationToken cancellationToken = default)
    {
        var record = await _inner.GetAsync(scheduleId, cancellationToken).ConfigureAwait(false);
        return record is not null && string.Equals(record.Definition.ScopeKey, TenantId, StringComparison.Ordinal)
            ? record
            : null;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentScheduleRecord>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        var all = await _inner.ListAsync(cancellationToken).ConfigureAwait(false);
        return all.Where(r => string.Equals(r.Definition.ScopeKey, TenantId, StringComparison.Ordinal)).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<bool> PauseAsync(
        string scheduleId,
        CancellationToken cancellationToken = default)
    {
        if (await GetAsync(scheduleId, cancellationToken).ConfigureAwait(false) is null)
            return false;

        return await _inner.PauseAsync(scheduleId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> ResumeAsync(
        string scheduleId,
        CancellationToken cancellationToken = default)
    {
        if (await GetAsync(scheduleId, cancellationToken).ConfigureAwait(false) is null)
            return false;

        return await _inner.ResumeAsync(scheduleId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> RemoveAsync(
        string scheduleId,
        CancellationToken cancellationToken = default)
    {
        if (await GetAsync(scheduleId, cancellationToken).ConfigureAwait(false) is null)
            return false;

        return await _inner.RemoveAsync(scheduleId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentScheduleRecord>> ListDueAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var due = await _inner.ListDueAsync(nowUtc, cancellationToken).ConfigureAwait(false);
        return due.Where(r => string.Equals(r.Definition.ScopeKey, TenantId, StringComparison.Ordinal)).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryAdvanceAsync(
        string scheduleId,
        DateTimeOffset expectedNextRunAtUtc,
        DateTimeOffset newNextRunAtUtc,
        DateTimeOffset lastTriggeredAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (await GetAsync(scheduleId, cancellationToken).ConfigureAwait(false) is null)
            return false;

        return await _inner.TryAdvanceAsync(
            scheduleId,
            expectedNextRunAtUtc,
            newNextRunAtUtc,
            lastTriggeredAtUtc,
            cancellationToken).ConfigureAwait(false);
    }
}
