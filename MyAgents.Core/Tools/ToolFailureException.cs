namespace MyAgents.Core.Tools;

/// <summary>
/// Signals a tool failure together with an explicit retryability classification, so the agent
/// loop and any configured retry policy can distinguish transient failures from terminal ones.
/// </summary>
/// <remarks>
/// Throwing this type is optional. Any other exception is treated as terminal
/// (<see cref="Retryable"/> is <see langword="false"/>) unless a
/// <see cref="ToolRetryPolicy.ShouldRetry"/> predicate says otherwise.
/// </remarks>
public sealed class ToolFailureException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ToolFailureException"/> class.
    /// </summary>
    /// <param name="message">A message the model can reason about.</param>
    /// <param name="retryable">
    /// <see langword="true"/> when the failure is transient and the call may be retried.
    /// </param>
    /// <param name="innerException">The underlying failure, if any.</param>
    public ToolFailureException(string message, bool retryable = false, Exception? innerException = null)
        : base(message, innerException)
    {
        Retryable = retryable;
    }

    /// <summary>
    /// Gets a value indicating whether the failure is transient and the call may be retried.
    /// </summary>
    public bool Retryable { get; }
}
