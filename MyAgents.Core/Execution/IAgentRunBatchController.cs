namespace MyAgents.Core.Execution;

/// <summary>Applies lifecycle controls to all nonterminal runs in a batch.</summary>
public interface IAgentRunBatchController
{
    /// <summary>
    /// Cancels nonterminal runs in a batch and returns the number affected. Leased runs receive a
    /// cancellation request that their workers observe through lease renewal.
    /// </summary>
    ValueTask<int> CancelBatchAsync(
        string batchId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels nonterminal runs in one scope's batch. Batch identifiers are tenant-scoped, so a tenant's cancel never
    /// reaches another tenant's runs (RFC 0011 D1). A <see langword="null"/> <paramref name="scopeKey"/> applies no
    /// scope filter.
    /// </summary>
    ValueTask<int> CancelBatchAsync(
        string batchId,
        string? scopeKey,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            $"Backend '{GetType().Name}' does not support scope-filtered batch cancels required for batched runs.");
}
