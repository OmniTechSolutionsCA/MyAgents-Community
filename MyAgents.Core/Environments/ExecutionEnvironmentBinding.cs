namespace MyAgents.Core.Environments;

/// <summary>
/// MAC's durable record linking a run to its execution environment (RFC 0019 §5.2). It holds references only: the
/// provider's handle and checkpoint IDs, never environment contents.
/// </summary>
/// <param name="BindingKey">The run ID, or the workflow session ID.</param>
/// <param name="ScopeKey">Tenant scope, matching <c>AgentRunRequest.ScopeKey</c>.</param>
/// <param name="ProviderId">The provider that owns the environment.</param>
/// <param name="ClientKey">
/// Key passed to the provider for the current acquisition, from <see cref="ClientKeyFor"/>. It is recorded before the
/// acquire call, so a retry after a crash can find the environment with it.
/// </param>
/// <param name="Handle">The provider's handle, or <see langword="null"/> between the acquire intent and its result.</param>
/// <param name="Status">Where the binding is in its lifecycle.</param>
/// <param name="Checkpoints">Recorded captures, oldest first. Only those a committed agent checkpoint references are live.</param>
/// <param name="FencingToken">The run lease's fencing token of the worker that last wrote the binding.</param>
/// <param name="Version">
/// Optimistic-concurrency version: <c>0</c> for a binding not yet saved. A successful
/// <see cref="IExecutionEnvironmentStore.TrySaveAsync"/> stores the binding at <c>Version + 1</c>.
/// </param>
public sealed record ExecutionEnvironmentBinding(
    string BindingKey,
    string? ScopeKey,
    string ProviderId,
    string ClientKey,
    string? Handle,
    EnvironmentBindingStatus Status,
    IReadOnlyList<EnvironmentCheckpointRef> Checkpoints,
    long FencingToken,
    long Version)
{
    /// <summary>
    /// The client key for the acquisition made under the lease with <paramref name="fencingToken"/>:
    /// <c>"{bindingKey}:env:{fencingToken}"</c>.
    /// </summary>
    /// <remarks>
    /// The key differs per lease because a resume may acquire a new environment from a capture while the previous one is
    /// still alive. A provider that is idempotent on the key would otherwise hand back the previous environment instead of
    /// the restored one. A lease makes at most one acquisition, so the key is still deterministic for a retry.
    /// </remarks>
    public static string ClientKeyFor(string bindingKey, long fencingToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingKey);
        return FormattableString.Invariant($"{bindingKey}:env:{fencingToken}");
    }
}
