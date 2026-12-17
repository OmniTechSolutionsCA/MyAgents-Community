namespace MyAgents.Core.Environments;

/// <summary>
/// Adapter over one sandbox, container, VM, or workspace provider (RFC 0019 §5.2). Implementations hold no durable
/// state of their own; MAC keeps it in the <see cref="ExecutionEnvironmentBinding"/>.
/// </summary>
/// <remarks>
/// Every call must tolerate a handle or checkpoint that is already gone: release and delete of something missing
/// succeed. Operations outside the declared <see cref="Capabilities"/> throw <see cref="NotSupportedException"/>.
/// Handles and checkpoint IDs may grant access to the environment, so implementations must not log their raw values.
/// </remarks>
public interface IExecutionEnvironmentProvider
{
    /// <summary>Stable identifier of the provider, recorded in each binding.</summary>
    string ProviderId { get; }

    /// <summary>The optional operations this provider supports.</summary>
    EnvironmentCapabilities Capabilities { get; }

    /// <summary>
    /// Creates an environment, from <paramref name="from"/> when given, and returns its handle. With
    /// <see cref="EnvironmentCapabilities.LookupByKey"/> the call is idempotent on <paramref name="clientKey"/>.
    /// </summary>
    /// <exception cref="EnvironmentCheckpointUnavailableException"><paramref name="from"/> no longer exists.</exception>
    ValueTask<string> AcquireAsync(
        EnvironmentSpec spec,
        string clientKey,
        EnvironmentCheckpointRef? from,
        CancellationToken cancellationToken = default);

    /// <summary>Finds the live environment acquired with <paramref name="clientKey"/>. Requires <see cref="EnvironmentCapabilities.LookupByKey"/>.</summary>
    ValueTask<string?> FindAsync(string clientKey, CancellationToken cancellationToken = default);

    /// <summary>Reports whether the environment behind <paramref name="handle"/> is running, suspended, or gone.</summary>
    ValueTask<EnvironmentProbe> ProbeAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>Captures the environment. Requires <see cref="EnvironmentCapabilities.Capture"/>.</summary>
    ValueTask<EnvironmentCheckpointRef> CaptureAsync(string handle, string label, CancellationToken cancellationToken = default);

    /// <summary>Rolls the live environment back to <paramref name="checkpoint"/>. Requires <see cref="EnvironmentCapabilities.RestoreInPlace"/>.</summary>
    /// <exception cref="EnvironmentCheckpointUnavailableException"><paramref name="checkpoint"/> no longer exists.</exception>
    ValueTask RestoreAsync(string handle, EnvironmentCheckpointRef checkpoint, CancellationToken cancellationToken = default);

    /// <summary>Pauses the environment with its memory kept. Requires <see cref="EnvironmentCapabilities.Suspend"/>.</summary>
    ValueTask SuspendAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>Resumes a paused environment. Requires <see cref="EnvironmentCapabilities.Suspend"/>.</summary>
    ValueTask ResumeAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>Ends the environment. Succeeds when it is already gone.</summary>
    ValueTask ReleaseAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>Deletes a capture. Succeeds when it is already gone.</summary>
    ValueTask DeleteCheckpointAsync(EnvironmentCheckpointRef checkpoint, CancellationToken cancellationToken = default);
}
