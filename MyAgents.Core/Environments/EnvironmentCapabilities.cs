namespace MyAgents.Core.Environments;

/// <summary>
/// Optional operations an <see cref="IExecutionEnvironmentProvider"/> supports (RFC 0019 §5.2). MAC relies only on the
/// capabilities a provider declares, because providers differ in what they can pause, capture, and restore.
/// </summary>
[Flags]
public enum EnvironmentCapabilities
{
    /// <summary>The provider can acquire and release environments, and nothing more.</summary>
    None = 0,

    /// <summary>The provider can create a restorable <see cref="EnvironmentCheckpointRef"/> of a live environment.</summary>
    Capture = 1,

    /// <summary>The provider can pause a live environment and resume it later with its memory kept.</summary>
    Suspend = 2,

    /// <summary>The provider can roll a live environment back to a checkpoint without acquiring a new one.</summary>
    RestoreInPlace = 4,

    /// <summary>
    /// The provider can find a live environment by the client key passed to
    /// <see cref="IExecutionEnvironmentProvider.AcquireAsync"/>, which makes acquisition idempotent across a crash.
    /// </summary>
    LookupByKey = 8,
}
