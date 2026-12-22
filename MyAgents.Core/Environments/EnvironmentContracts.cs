namespace MyAgents.Core.Environments;

/// <summary>Capabilities a provider declares so the coordinator only uses operations it supports (RFC 0019).</summary>
[Flags]
public enum EnvironmentCapabilities
{
    /// <summary>The provider exposes no optional operations.</summary>
    None = 0,

    /// <summary>The provider can create a restorable checkpoint.</summary>
    Capture = 1,

    /// <summary>The provider can pause a live environment and resume it later with memory kept.</summary>
    Suspend = 2,

    /// <summary>The provider can roll a live environment back to a checkpoint in place.</summary>
    RestoreInPlace = 4,

    /// <summary>The provider can find a live environment by the client key passed at acquire.</summary>
    LookupByKey = 8,
}

/// <summary>Isolation level provided by an execution environment (RFC 0020 §5.1).</summary>
public enum EnvironmentIsolation
{
    /// <summary>Runs as the host process's user on the host.</summary>
    None = 0,

    /// <summary>OS-level confinement of a host process.</summary>
    Process = 1,

    /// <summary>Shared-kernel container.</summary>
    Container = 2,

    /// <summary>Own kernel per environment.</summary>
    VirtualMachine = 3,
}

/// <summary>Result of probing the provider for a live handle.</summary>
public enum EnvironmentProbe
{
    /// <summary>The environment is running and can be used.</summary>
    Running,

    /// <summary>The environment is paused with its state kept.</summary>
    Suspended,

    /// <summary>The provider no longer has the environment.</summary>
    Gone,
}

/// <summary>Lifecycle state of a durable environment binding.</summary>
public enum EnvironmentBindingStatus
{
    /// <summary>Acquisition was intended; the handle may or may not exist yet.</summary>
    Acquiring,

    /// <summary>The environment is live and usable.</summary>
    Active,

    /// <summary>The environment is paused with its state kept.</summary>
    Suspended,

    /// <summary>Release was intended; the provider call may not have completed.</summary>
    Releasing,

    /// <summary>The environment was released; the binding is no longer open.</summary>
    Released,
}

/// <summary>Describes the environment a run asks its provider to acquire.</summary>
public sealed record EnvironmentSpec(
    string ProviderId,
    string Template,
    IReadOnlyDictionary<string, string>? Options = null);

/// <summary>A provider-made, restorable capture of an environment.</summary>
public sealed record EnvironmentCheckpointRef(
    string Id,
    string Kind,
    DateTimeOffset CreatedAt);

/// <summary>
/// Durable record linking a run (or workflow session) to its execution environment: provider handle, checkpoint
/// references, status, and the lease fencing token that last wrote it (RFC 0019 §5.2).
/// </summary>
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
    /// <summary>When set under <see cref="EnvironmentTerminalPolicy.Retain"/>, the time after which the reaper releases the environment.</summary>
    public DateTimeOffset? RetainedUntil { get; init; }
}

/// <summary>Adapter over one sandbox/workspace provider. Implementations keep no durable state; the binding does.</summary>
public interface IExecutionEnvironmentProvider
{
    /// <summary>Stable provider identifier.</summary>
    string ProviderId { get; }

    /// <summary>Optional operations this provider supports.</summary>
    EnvironmentCapabilities Capabilities { get; }

    /// <summary>Isolation level of environments from this provider (RFC 0020 §5.1).</summary>
    EnvironmentIsolation Isolation => EnvironmentIsolation.None;

    /// <summary>Creates (or restores from <paramref name="from"/>) an environment. Must be idempotent on <paramref name="clientKey"/> when <see cref="EnvironmentCapabilities.LookupByKey"/> is declared.</summary>
    ValueTask<string> AcquireAsync(
        EnvironmentSpec spec,
        string clientKey,
        EnvironmentCheckpointRef? from,
        CancellationToken cancellationToken = default);

    /// <summary>Finds the environment previously acquired with <paramref name="clientKey"/>, if the provider supports lookup by key.</summary>
    ValueTask<string?> FindAsync(string clientKey, CancellationToken cancellationToken = default);

    /// <summary>Reports whether <paramref name="handle"/> is running, suspended, or gone.</summary>
    ValueTask<EnvironmentProbe> ProbeAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>Captures the current state of <paramref name="handle"/> as a restorable checkpoint.</summary>
    ValueTask<EnvironmentCheckpointRef> CaptureAsync(
        string handle,
        string label,
        CancellationToken cancellationToken = default);

    /// <summary>Rolls a live environment back to <paramref name="checkpoint"/> in place.</summary>
    ValueTask RestoreAsync(
        string handle,
        EnvironmentCheckpointRef checkpoint,
        CancellationToken cancellationToken = default);

    /// <summary>Pauses a live environment with its memory/state kept.</summary>
    ValueTask SuspendAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>Resumes a suspended environment.</summary>
    ValueTask ResumeAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>Releases the environment. Must be idempotent when the handle is already gone.</summary>
    ValueTask ReleaseAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>Deletes a provider checkpoint that no committed agent checkpoint references.</summary>
    ValueTask DeleteCheckpointAsync(
        EnvironmentCheckpointRef checkpoint,
        CancellationToken cancellationToken = default);
}

/// <summary>Pluggable persistence boundary for environment bindings.</summary>
public interface IExecutionEnvironmentStore
{
    /// <summary>Gets the binding for <paramref name="bindingKey"/>, or null when none exists.</summary>
    ValueTask<ExecutionEnvironmentBinding?> GetAsync(
        string bindingKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts or replaces when <see cref="ExecutionEnvironmentBinding.Version"/> matches the stored version
    /// (0 for insert) and <see cref="ExecutionEnvironmentBinding.FencingToken"/> is greater than or equal to the
    /// stored token. A successful save stores Version + 1. Returns false on conflict; never overwrites a newer owner.
    /// </summary>
    ValueTask<bool> TrySaveAsync(
        ExecutionEnvironmentBinding binding,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the binding when its stored version matches <paramref name="expectedVersion"/>.</summary>
    ValueTask<bool> TryDeleteAsync(
        string bindingKey,
        long expectedVersion,
        CancellationToken cancellationToken = default);

    /// <summary>Bindings not in <see cref="EnvironmentBindingStatus.Released"/> status, oldest first, for the reaper.</summary>
    IAsyncEnumerable<ExecutionEnvironmentBinding> ListOpenAsync(
        int limit,
        CancellationToken cancellationToken = default);
}

/// <summary>What a tool sees while its run executes (RFC 0019 §5.2).</summary>
public interface IExecutionEnvironment
{
    /// <summary>Stable provider identifier.</summary>
    string ProviderId { get; }

    /// <summary>Isolation level of the environment.</summary>
    EnvironmentIsolation Isolation { get; }

    /// <summary>Returns the provider handle, acquiring the environment lazily on first use.</summary>
    ValueTask<string> GetHandleAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns provider-native services, if any.</summary>
    object? GetService(Type serviceType, object? serviceKey = null);
}

/// <summary>Stable failure codes recorded when an execution environment operation fails a run.</summary>
public static class EnvironmentFailureCodes
{
    /// <summary>The referenced environment checkpoint is permanently unavailable; the run is not retried.</summary>
    public const string CheckpointUnavailable = "environment_checkpoint_unavailable";
}

/// <summary>Thrown by a provider when a referenced environment checkpoint no longer exists. Permanent, non-retryable.</summary>
public sealed class EnvironmentCheckpointUnavailableException : Exception
{
    /// <summary>Creates the exception for the supplied provider.</summary>
    public EnvironmentCheckpointUnavailableException(string providerId)
        : base($"The execution environment provider '{providerId}' no longer has the referenced environment checkpoint.")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ProviderId = providerId;
    }

    /// <summary>Creates the exception with an inner cause.</summary>
    public EnvironmentCheckpointUnavailableException(string providerId, Exception innerException)
        : base($"The execution environment provider '{providerId}' no longer has the referenced environment checkpoint.",
            innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ProviderId = providerId;
    }

    /// <summary>Identifier of the provider reporting the missing checkpoint.</summary>
    public string ProviderId { get; }
}

/// <summary>Convenience accessors for <see cref="IExecutionEnvironment"/> features (RFC 0020 §5.1).</summary>
public static class ExecutionEnvironmentExtensions
{
    /// <summary>Returns a feature from the environment, or null when the provider does not supply it.</summary>
    public static T? GetService<T>(this IExecutionEnvironment environment, object? key = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(environment);
        return environment.GetService(typeof(T), key) as T;
    }

    /// <summary>Returns a feature from the environment, throwing when the provider does not supply it.</summary>
    public static T GetRequiredService<T>(this IExecutionEnvironment environment, object? key = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(environment);
        return environment.GetService(typeof(T), key) as T
            ?? throw new NotSupportedException(
                $"The execution environment for provider '{environment.ProviderId}' does not provide '{typeof(T).Name}'.");
    }
}

/// <summary>
/// Ambient access to the current run's environment. Set by the worker around handler execution so tool calls in the
/// turn can reach their environment without threading it through every tool signature.
/// </summary>
public static class ExecutionEnvironmentContext
{
    private static readonly AsyncLocal<IExecutionEnvironment?> s_current = new();

    /// <summary>The environment bound to the current run, or null when none is configured.</summary>
    public static IExecutionEnvironment? Current => s_current.Value;

    /// <summary>Sets the ambient environment until the returned scope is disposed.</summary>
    public static IDisposable Push(IExecutionEnvironment? environment)
    {
        var previous = s_current.Value;
        s_current.Value = environment;
        return new Scope(previous);
    }

    private sealed class Scope(IExecutionEnvironment? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            s_current.Value = previous;
        }
    }
}
