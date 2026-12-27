namespace MyAgents.Core.Tools;

/// <summary>
/// Describes how a tool invocation is retried and timed out.
/// </summary>
/// <remarks>
/// <para>
/// Retries are opt-in: <see cref="MaxAttempts"/> defaults to <c>1</c>, meaning a single attempt
/// and no retry, because the framework cannot know whether a tool is idempotent.
/// </para>
/// <para>
/// A policy registered for a specific tool name in <see cref="ToolPolicyRegistry"/> takes
/// precedence over the runtime-wide default. A timeout is treated as a retryable failure.
/// </para>
/// </remarks>
public sealed record ToolRetryPolicy
{
    /// <summary>
    /// Gets the total number of attempts, including the first. Must be at least one.
    /// </summary>
    public int MaxAttempts { get; init; } = 1;

    /// <summary>
    /// Gets the per-attempt timeout. <see langword="null"/> means no timeout.
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// Gets the delay before the second attempt. Later attempts scale by
    /// <see cref="BackoffMultiplier"/>.
    /// </summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.Zero;

    /// <summary>
    /// Gets the exponential backoff multiplier applied to <see cref="InitialDelay"/> after each
    /// failed attempt. A value of <c>1.0</c> keeps the delay constant.
    /// </summary>
    public double BackoffMultiplier { get; init; } = 1.0;

    /// <summary>
    /// Gets the upper bound applied to any computed delay.
    /// </summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets the jitter factor in the range <c>[0, 1]</c>. A value of <c>0.2</c> randomizes each
    /// delay by ±20%.
    /// </summary>
    public double JitterFactor { get; init; }

    /// <summary>
    /// Gets an optional predicate deciding whether a specific exception is retryable. When
    /// <see langword="null"/>, <see cref="ToolRetryExecutor.DefaultShouldRetry"/> is used.
    /// </summary>
    public Func<Exception, bool>? ShouldRetry { get; init; }

    /// <summary>
    /// Validates the policy, throwing when a value is out of range.
    /// </summary>
    public void Validate()
    {
        if (MaxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxAttempts), MaxAttempts, "MaxAttempts must be at least one.");
        if (Timeout is { } timeout && timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(Timeout), timeout, "The timeout must be positive.");
        if (InitialDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(InitialDelay), InitialDelay, "The initial delay must not be negative.");
        if (!double.IsFinite(BackoffMultiplier) || BackoffMultiplier < 1.0)
            throw new ArgumentOutOfRangeException(nameof(BackoffMultiplier), BackoffMultiplier, "The backoff multiplier must be finite and at least 1.0.");
        if (MaxDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(MaxDelay), MaxDelay, "The maximum delay must not be negative.");
        if (!double.IsFinite(JitterFactor) || JitterFactor is < 0.0 or > 1.0)
            throw new ArgumentOutOfRangeException(nameof(JitterFactor), JitterFactor, "The jitter factor must be finite and between 0.0 and 1.0.");
    }
}
