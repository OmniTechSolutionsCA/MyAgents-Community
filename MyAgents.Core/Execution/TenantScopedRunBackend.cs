using MyAgents.Core.Security;

namespace MyAgents.Core.Execution;

/// <summary>
/// Fail-closed decorator over <see cref="IAgentRunBackend"/> that enforces tenant ownership
/// via <see cref="AgentRunRequest.ScopeKey"/>.
/// </summary>
public sealed class TenantScopedRunBackend :
    IAgentRunBackend,
    IAgentRunControlPlane,
    IAgentRunBatchCatalog,
    IAgentRunBatchController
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
        RequireControlPlane();

        // One tenant-checked read, then submit through this decorator so the replay stays in the tenant's scope.
        var record = await GetAsync(runId, cancellationToken).ConfigureAwait(false);
        if (record is null || !AgentRunReplay.IsReplayable(record.Status))
            return null;

        return await SubmitAsync(
            AgentRunReplay.CreateRequest(record, DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<AgentRunReplayBatchResult> ReplayBatchAsync(
        AgentRunQuery filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        RequireControlPlane();
        // List and submit through this decorator so both halves stay pinned to the tenant.
        return AgentRunReplay.ReplayBatchAsync(this, this, filter with { ScopeKey = TenantId }, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Batch identifiers are tenant-scoped (RFC 0011 D1), so this only ever sees this tenant's runs.</remarks>
    public ValueTask<IReadOnlyList<AgentRunRecord>> GetBatchRunsAsync(
        string batchId,
        CancellationToken cancellationToken = default)
        => RequireBatchCatalog().GetBatchRunsAsync(batchId, TenantId, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Batch identifiers are tenant-scoped (RFC 0011 D1), so this only ever sees this tenant's runs.</remarks>
    public ValueTask<IReadOnlyList<AgentRunRecord>> GetBatchRunsAsync(
        string batchId,
        string? scopeKey,
        CancellationToken cancellationToken = default)
    {
        EnsureScopeOwned(scopeKey);
        return GetBatchRunsAsync(batchId, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Batch identifiers are tenant-scoped (RFC 0011 D1), so a cancel never reaches another tenant's runs.</remarks>
    public ValueTask<int> CancelBatchAsync(
        string batchId,
        CancellationToken cancellationToken = default)
        => RequireBatchController().CancelBatchAsync(batchId, TenantId, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Batch identifiers are tenant-scoped (RFC 0011 D1), so a cancel never reaches another tenant's runs.</remarks>
    public ValueTask<int> CancelBatchAsync(
        string batchId,
        string? scopeKey,
        CancellationToken cancellationToken = default)
    {
        EnsureScopeOwned(scopeKey);
        return CancelBatchAsync(batchId, cancellationToken);
    }

    private IAgentRunBatchCatalog RequireBatchCatalog() =>
        _inner as IAgentRunBatchCatalog
        ?? throw new NotSupportedException(
            $"Inner backend '{_inner.GetType().Name}' does not implement {nameof(IAgentRunBatchCatalog)}.");

    private IAgentRunBatchController RequireBatchController() =>
        _inner as IAgentRunBatchController
        ?? throw new NotSupportedException(
            $"Inner backend '{_inner.GetType().Name}' does not implement {nameof(IAgentRunBatchController)}.");

    private void EnsureScopeOwned(string? scopeKey)
    {
        if (scopeKey is not null && !string.Equals(scopeKey, TenantId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(
                $"Scope '{scopeKey}' does not belong to tenant '{TenantId}'.");
        }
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
