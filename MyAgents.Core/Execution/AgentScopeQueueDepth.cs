namespace MyAgents.Core.Execution;

/// <summary>
/// Aggregate run counts for a single scope key, used for multi-tenant queue visibility and alerting.
/// </summary>
public sealed record AgentScopeQueueDepth(
    string ScopeKey,
    int QueuedCount,
    int LeasedCount,
    int WaitingForInputCount,
    int FailedCount);
