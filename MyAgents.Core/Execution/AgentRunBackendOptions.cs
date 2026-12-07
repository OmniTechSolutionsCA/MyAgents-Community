namespace MyAgents.Core.Execution;

/// <summary>Optional per-scope admission and execution limits applied atomically by a run backend.</summary>
public sealed record AgentRunBackendOptions
{
    /// <summary>Maximum nonterminal runs accepted for one scope; null means unlimited.</summary>
    public int? MaxOutstandingRunsPerScope { get; init; }

    /// <summary>Maximum simultaneously leased runs for one scope; null means unlimited.</summary>
    public int? MaxLeasedRunsPerScope { get; init; }

    /// <summary>Optional per-scope quota provider that overrides global limits per tenant/scope.</summary>
    public IAgentTenantQuotaProvider? QuotaProvider { get; init; }

    /// <summary>Resolves the effective outstanding-run limit for <paramref name="scopeKey"/>.</summary>
    public async ValueTask<int?> ResolveMaxOutstandingRunsAsync(
        string scopeKey,
        CancellationToken cancellationToken = default)
    {
        if (QuotaProvider is not null)
        {
            var quota = await QuotaProvider.GetQuotaAsync(scopeKey, cancellationToken).ConfigureAwait(false);
            if (quota?.MaxOutstandingRuns is { } overrideLimit)
                return overrideLimit;
        }

        return MaxOutstandingRunsPerScope;
    }

    /// <summary>Resolves the effective leased-run concurrency limit for <paramref name="scopeKey"/>.</summary>
    public async ValueTask<int?> ResolveMaxLeasedRunsAsync(
        string scopeKey,
        CancellationToken cancellationToken = default)
    {
        if (QuotaProvider is not null)
        {
            var quota = await QuotaProvider.GetQuotaAsync(scopeKey, cancellationToken).ConfigureAwait(false);
            if (quota?.MaxLeasedRuns is { } overrideLimit)
                return overrideLimit;
        }

        return MaxLeasedRunsPerScope;
    }

    /// <summary>Validates configured limits.</summary>
    public void Validate()
    {
        if (MaxOutstandingRunsPerScope is { } outstanding)
            ArgumentOutOfRangeException.ThrowIfLessThan(outstanding, 1);
        if (MaxLeasedRunsPerScope is { } leased)
            ArgumentOutOfRangeException.ThrowIfLessThan(leased, 1);
    }
}
