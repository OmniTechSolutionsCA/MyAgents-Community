namespace MyAgents.Core.Environments;

/// <summary>Where an <see cref="ExecutionEnvironmentBinding"/> is in its lifecycle (RFC 0019 §5.4, §5.6).</summary>
public enum EnvironmentBindingStatus
{
    /// <summary>
    /// The intent to acquire is recorded and the provider may or may not have created the environment yet. A binding
    /// left here by a crash has no handle; a provider with <see cref="EnvironmentCapabilities.LookupByKey"/> can still
    /// find the environment by its client key.
    /// </summary>
    Acquiring = 0,

    /// <summary>The environment exists and its handle is recorded.</summary>
    Active = 1,

    /// <summary>The environment is paused while its run waits for input.</summary>
    Suspended = 2,

    /// <summary>The environment is being released; the release may not have finished.</summary>
    Releasing = 3,

    /// <summary>The environment was released. Nothing is left to clean up for this binding.</summary>
    Released = 4,
}
