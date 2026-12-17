namespace MyAgents.Core.Environments;

/// <summary>
/// A provider definitively no longer has an environment capture that an agent checkpoint references (RFC 0019 §5.5).
/// This is permanent: retrying cannot bring the capture back, and MAC never substitutes a fresh or older environment.
/// </summary>
/// <remarks>
/// Temporary outages and timeouts are not this exception; they stay ordinary, retryable provider failures. The message
/// names the provider but never the checkpoint ID, which may grant access to the captured contents.
/// </remarks>
public sealed class EnvironmentCheckpointUnavailableException : Exception
{
    /// <summary>Stable error code recorded on the failed run.</summary>
    public const string ErrorCode = "environment_checkpoint_unavailable";

    /// <summary>Creates the exception for the provider that lost the capture.</summary>
    public EnvironmentCheckpointUnavailableException(string providerId)
        : this(providerId, innerException: null)
    {
    }

    /// <summary>Creates the exception for the provider that lost the capture, with the provider's own error.</summary>
    public EnvironmentCheckpointUnavailableException(string providerId, Exception? innerException)
        : base(
            $"The environment capture referenced by the agent checkpoint no longer exists in provider '{providerId}'. " +
            "The run cannot resume consistently: restore that exact capture in the provider, or start a new run.",
            innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ProviderId = providerId;
    }

    /// <summary>The provider that lost the capture.</summary>
    public string ProviderId { get; }
}
