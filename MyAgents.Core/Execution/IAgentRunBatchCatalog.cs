namespace MyAgents.Core.Execution;

/// <summary>Queries persisted run outcomes grouped by their optional batch identifier.</summary>
public interface IAgentRunBatchCatalog
{
    /// <summary>Returns runs for a batch ordered by creation time and run identifier.</summary>
    ValueTask<IReadOnlyList<AgentRunRecord>> GetBatchRunsAsync(
        string batchId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns runs for a batch inside one scope. Batch identifiers are tenant-scoped: the same batch ID in another
    /// scope is a different batch, so a tenant cannot observe or cancel another tenant's runs (RFC 0011 D1).
    /// A <see langword="null"/> <paramref name="scopeKey"/> applies no scope filter.
    /// </summary>
    ValueTask<IReadOnlyList<AgentRunRecord>> GetBatchRunsAsync(
        string batchId,
        string? scopeKey,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            $"Backend '{GetType().Name}' does not support scope-filtered batch lookups required for batched runs.");
}
