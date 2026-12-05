namespace MyAgents.Core.Execution;

/// <summary>
/// Optional routing filter supplied to <see cref="IAgentRunBackend.ClaimAsync(string, TimeSpan, AgentRunClaimFilter?, CancellationToken)"/>
/// so heterogeneous workers claim only runs for handlers and/or scopes they serve.
/// </summary>
/// <param name="HandlerIds">
/// Optional set of <see cref="IAgentRunHandler.HandlerId"/> values this worker can execute.
/// When <see langword="null"/> or empty, any handler is eligible.
/// </param>
/// <param name="ScopeKey">
/// Optional tenant/scope key to restrict claims to a single scope (e.g., dedicated per-tenant workers).
/// </param>
public sealed record AgentRunClaimFilter(
    IReadOnlyCollection<string>? HandlerIds = null,
    string? ScopeKey = null);
