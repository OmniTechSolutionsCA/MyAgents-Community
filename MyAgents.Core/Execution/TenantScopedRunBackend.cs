using MyAgents.Core.Security;

namespace MyAgents.Core.Execution;

/// <summary>
/// Fail-closed decorator over <see cref="IAgentRunBackend"/> that enforces tenant ownership
/// via <see cref="AgentRunRequest.ScopeKey"/>.
/// </summary>
public sealed class TenantScopedRunBackend : IAgentRunBackend, IAgentRunControlPlane
{
    private readonly IAgentRunBackend _inner;

    /// <summary>The tenant identifier enforced by this decorator.</summary>
    public string TenantId { get; }

    /// <summary>Wraps an <see cref="IAgentRunBackend"/> with fail-closed isolation for <paramref name="tenantId"/>.</summary>
    public TenantScopedRunBackend(IAgentRunBackend inner, string tenantId)
        : this(inner, new AgentTenantContext(tenantId))
    {
    }

    /// <summary>Wraps an <see cref="IAgentRunBackend"/> with fail-closed isolation for <paramref name="tenantContext"/>.</summary>
    public TenantScopedRunBackend(IAgentRunBackend inner, AgentTenantContext tenantContext)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        ArgumentNullException.ThrowIfNull(tenantContext);
        TenantId = tenantContext.TenantId;
    }

    /// <inheritdoc />
    public ValueTask<AgentRunSubmission> SubmitAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ScopeKey is not null && !string.Equals(request.ScopeKey, TenantId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(
                $"Run request ScopeKey '{request.ScopeKey}' does not match tenant '{TenantId}'.");
        }

        var scoped = request.ScopeKey is null ? request with { ScopeKey = TenantId } : request;
        return _inner.SubmitAsync(scoped, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<AgentRunRecord?> GetAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        var record = await _inner.GetAsync(runId, cancellationToken).ConfigureAwait(false);
        return record is not null && string.Equals(record.Request.ScopeKey, TenantId, StringComparison.Ordinal)
            ? record
            : null;
    }

    /// <inheritdoc />
    public ValueTask<AgentRunLease?> ClaimAsync(
        string workerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
        => ClaimAsync(workerId, leaseDuration, filter: null, cancellationToken);

    /// <inheritdoc />
    public ValueTask<AgentRunLease?> ClaimAsync(
        string workerId,
        TimeSpan leaseDuration,
        AgentRunClaimFilter? filter,
        CancellationToken cancellationToken = default)
    {
        if (filter?.ScopeKey is not null && !string.Equals(filter.ScopeKey, TenantId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(
                $"Claim filter ScopeKey '{filter.ScopeKey}' does not match tenant '{TenantId}'.");
        }

        var effectiveFilter = filter is null
            ? new AgentRunClaimFilter(ScopeKey: TenantId)
            : filter with { ScopeKey = TenantId };
        return _inner.ClaimAsync(workerId, leaseDuration, effectiveFilter, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<AgentRunLeaseRenewal> RenewLeaseAsync(
        AgentRunLease lease,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        EnsureLeaseOwned(lease);
        return _inner.RenewLeaseAsync(lease, leaseDuration, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> SaveCheckpointAsync(
        AgentRunLease lease,
        string checkpointJson,
        CancellationToken cancellationToken = default)
    {
        EnsureLeaseOwned(lease);
        return _inner.SaveCheckpointAsync(lease, checkpointJson, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> CompleteAsync(
        AgentRunLease lease,
        string? outputJson = null,
        CancellationToken cancellationToken = default)
    {
        EnsureLeaseOwned(lease);
        return _inner.CompleteAsync(lease, outputJson, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> WaitForInputAsync(
        AgentRunLease lease,
        string checkpointJson,
        string pendingInputDescription,
        CancellationToken cancellationToken = default)
    {
        EnsureLeaseOwned(lease);
        return _inner.WaitForInputAsync(lease, checkpointJson, pendingInputDescription, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<bool> ResumeAsync(
        string runId,
        string resumeInputJson,
        CancellationToken cancellationToken = default)
    {
        if (await GetAsync(runId, cancellationToken).ConfigureAwait(false) is null)
            return false;

        return await _inner.ResumeAsync(runId, resumeInputJson, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<bool> RetryAsync(
        AgentRunLease lease,
        AgentRunFailure failure,
        TimeSpan retryDelay,
        CancellationToken cancellationToken = default)
    {
        EnsureLeaseOwned(lease);
        return _inner.RetryAsync(lease, failure, retryDelay, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> FailAsync(
        AgentRunLease lease,
        AgentRunFailure failure,
        CancellationToken cancellationToken = default)
    {
        EnsureLeaseOwned(lease);
        return _inner.FailAsync(lease, failure, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<bool> CancelAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        if (await GetAsync(runId, cancellationToken).ConfigureAwait(false) is null)
            return false;

        return await _inner.CancelAsync(runId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentRunRecord>> ListRunsAsync(
        AgentRunQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var controlPlane = RequireControlPlane();
        return controlPlane.ListRunsAsync(query with { ScopeKey = TenantId }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentScopeQueueDepth>> GetQueueDepthsAsync(
        string? scopeKey = null,
        CancellationToken cancellationToken = default)
    {
        var controlPlane = RequireControlPlane();
        return controlPlane.GetQueueDepthsAsync(TenantId, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<AgentRunSubmission?> ReplayAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        var controlPlane = RequireControlPlane();
        if (await GetAsync(runId, cancellationToken).ConfigureAwait(false) is null)
            return null;

        return await controlPlane.ReplayAsync(runId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentRunSubmission>> ReplayBatchAsync(
        AgentRunQuery filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var controlPlane = RequireControlPlane();
        return controlPlane.ReplayBatchAsync(filter with { ScopeKey = TenantId }, cancellationToken);
    }

    private IAgentRunControlPlane RequireControlPlane() =>
        _inner as IAgentRunControlPlane
        ?? throw new NotSupportedException($"Inner backend '{_inner.GetType().Name}' does not implement {nameof(IAgentRunControlPlane)}.");

    private void EnsureLeaseOwned(AgentRunLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (!string.Equals(lease.Request.ScopeKey, TenantId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(
                $"Lease for run '{lease.RunId}' does not belong to tenant '{TenantId}'.");
        }
    }
}
