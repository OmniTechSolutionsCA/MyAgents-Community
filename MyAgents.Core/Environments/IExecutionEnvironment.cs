namespace MyAgents.Core.Environments;

/// <summary>
/// The execution environment of the current run, as a tool sees it (RFC 0019 §5.2, RFC 0020 §5.1). Acquisition is lazy:
/// a run that never asks for its handle never creates an environment.
/// </summary>
public interface IExecutionEnvironment
{
    /// <summary>The provider behind the environment.</summary>
    string ProviderId { get; }

    /// <summary>How strongly the environment separates commands from the host.</summary>
    EnvironmentIsolation Isolation { get; }

    /// <summary>Returns the provider's handle, acquiring the environment on first use.</summary>
    ValueTask<string> GetHandleAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a feature of the environment, such as a command runner or file system, or a provider-native object, or
    /// <see langword="null"/> when it has none of that type. Obtaining a feature does not acquire the environment.
    /// </summary>
    object? GetService(Type serviceType, object? serviceKey = null);
}
