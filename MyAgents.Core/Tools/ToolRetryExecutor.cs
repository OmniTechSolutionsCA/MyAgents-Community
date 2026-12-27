namespace MyAgents.Core.Tools;

/// <summary>
/// Executes a tool invocation under a <see cref="ToolRetryPolicy"/>, applying a per-attempt
/// timeout, exponential backoff, jitter, and a retryability predicate.
/// </summary>
public static class ToolRetryExecutor
{
    /// <summary>
    /// The default retryability predicate: caller cancellation is never retried, an explicit
    /// <see cref="ToolFailureException"/> is retried only when it is marked retryable, and any
    /// other exception is treated as transient.
    /// </summary>
    /// <param name="exception">The exception thrown by the tool.</param>
    public static bool DefaultShouldRetry(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            OperationCanceledException => false,
            ToolFailureException failure => failure.Retryable,
            _ => true,
        };
    }

    /// <summary>
    /// Invokes <paramref name="action"/> under <paramref name="policy"/>.
    /// </summary>
    /// <typeparam name="T">The tool result type.</typeparam>
    /// <param name="toolName">The tool name, used in timeout messages.</param>
    /// <param name="policy">The retry policy to apply.</param>
    /// <param name="action">The invocation to run.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The result of the first successful attempt.</returns>
    /// <exception cref="TimeoutException">An attempt exceeded <see cref="ToolRetryPolicy.Timeout"/>.</exception>
    public static async ValueTask<T> ExecuteAsync<T>(
        string toolName,
        ToolRetryPolicy policy,
        Func<CancellationToken, ValueTask<T>> action,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(action);
        policy.Validate();

        var shouldRetry = policy.ShouldRetry ?? DefaultShouldRetry;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await InvokeOnceAsync(toolName, policy.Timeout, action, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                attempt < policy.MaxAttempts &&
                !cancellationToken.IsCancellationRequested &&
                shouldRetry(exception))
            {
                var delay = ComputeDelay(policy, attempt);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static TimeSpan ComputeDelay(ToolRetryPolicy policy, int attempt)
        => ComputeDelay(policy, attempt, static () => Random.Shared.NextDouble());

    internal static TimeSpan ComputeDelay(ToolRetryPolicy policy, int attempt, Func<double> nextRandomUnit)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(nextRandomUnit);

        var maxMilliseconds = policy.MaxDelay.TotalMilliseconds;
        if (policy.InitialDelay <= TimeSpan.Zero || maxMilliseconds <= 0)
            return TimeSpan.Zero;

        var exponent = Math.Max(0, attempt - 1);
        var delayMilliseconds = policy.InitialDelay.TotalMilliseconds *
            Math.Pow(policy.BackoffMultiplier, exponent);
        delayMilliseconds = BoundDelay(delayMilliseconds, maxMilliseconds);

        if (policy.JitterFactor > 0)
        {
            var unit = Math.Clamp(nextRandomUnit(), 0.0, 1.0);
            var offset = (unit * 2 - 1) * policy.JitterFactor;
            delayMilliseconds *= 1 + offset;
        }

        delayMilliseconds = BoundDelay(delayMilliseconds, maxMilliseconds);
        return TimeSpan.FromMilliseconds(Math.Min(delayMilliseconds, TimeSpan.MaxValue.TotalMilliseconds));
    }

    private static double BoundDelay(double milliseconds, double maxMilliseconds)
    {
        if (double.IsNaN(milliseconds) || milliseconds < 0)
            return 0;
        if (!double.IsFinite(milliseconds) || milliseconds > maxMilliseconds)
            return maxMilliseconds;
        return milliseconds;
    }

    private static async ValueTask<T> InvokeOnceAsync<T>(
        string toolName,
        TimeSpan? timeout,
        Func<CancellationToken, ValueTask<T>> action,
        CancellationToken cancellationToken)
    {
        if (timeout is not { } timeoutValue)
            return await action(cancellationToken).ConfigureAwait(false);

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeoutValue);
        try
        {
            return await action(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && timeoutSource.IsCancellationRequested)
        {
            throw new TimeoutException($"Tool '{toolName}' did not complete within {timeoutValue}.", exception);
        }
    }
}
