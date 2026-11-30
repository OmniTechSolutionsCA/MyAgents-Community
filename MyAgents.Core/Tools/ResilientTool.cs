namespace MyAgents.Core.Tools;

/// <summary>
/// Decorates an <see cref="ITool"/> with an optional per-invocation timeout and an optional
/// retry policy, without changing the tool's advertised name, description, or schema.
/// </summary>
/// <remarks>
/// Retries are opt-in (<c>maxAttempts</c> defaults to 1) because the decorator cannot know
/// whether a tool is idempotent. When a timeout elapses the decorator throws
/// <see cref="TimeoutException"/>; a caller-initiated cancellation is always propagated as
/// <see cref="OperationCanceledException"/> and is never retried. A
/// <see cref="ToolFailureException"/> is retried only when it is marked retryable.
/// </remarks>
public sealed class ResilientTool : IContentTool
{
    private readonly ITool _inner;
    private readonly ToolRetryPolicy _policy;

    /// <summary>
    /// Creates a resilient wrapper around <paramref name="inner"/>.
    /// </summary>
    /// <param name="inner">The tool to decorate.</param>
    /// <param name="timeout">Optional per-attempt timeout. Null means no timeout.</param>
    /// <param name="maxAttempts">Total number of attempts, including the first. Must be at least 1.</param>
    /// <param name="retryDelay">Optional delay between attempts.</param>
    public ResilientTool(ITool inner, TimeSpan? timeout = null, int maxAttempts = 1, TimeSpan? retryDelay = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        if (timeout is { } timeoutValue && timeoutValue <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), timeoutValue, "The timeout must be positive.");
        if (retryDelay is { } delayValue && delayValue < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retryDelay), delayValue, "The retry delay must not be negative.");

        _inner = inner;
        _policy = new ToolRetryPolicy
        {
            MaxAttempts = maxAttempts,
            Timeout = timeout,
            InitialDelay = retryDelay ?? TimeSpan.Zero,
        };
    }

    /// <inheritdoc />
    public string Name => _inner.Name;

    /// <inheritdoc />
    public string? Description => _inner.Description;

    /// <inheritdoc />
    public string? ParametersSchemaJson => _inner.ParametersSchemaJson;

    /// <inheritdoc />
    public async ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
    {
        if (_inner is not IContentTool contentTool)
            return await ExecuteAsync(ct => _inner.InvokeAsync(jsonArguments, ct), cancellationToken).ConfigureAwait(false);

        var parts = await ExecuteAsync(ct => contentTool.InvokeContentAsync(jsonArguments, ct), cancellationToken)
            .ConfigureAwait(false);
        return ToolContentText.Summarize(parts);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentContent>> InvokeContentAsync(
        string jsonArguments,
        CancellationToken cancellationToken = default)
    {
        if (_inner is IContentTool contentTool)
            return await ExecuteAsync(ct => contentTool.InvokeContentAsync(jsonArguments, ct), cancellationToken)
                .ConfigureAwait(false);

        var result = await ExecuteAsync(ct => _inner.InvokeAsync(jsonArguments, ct), cancellationToken)
            .ConfigureAwait(false);
        return [new TextAgentContent(result)];
    }

    private ValueTask<T> ExecuteAsync<T>(
        Func<CancellationToken, ValueTask<T>> action,
        CancellationToken cancellationToken)
        => ToolRetryExecutor.ExecuteAsync(Name, _policy, action, cancellationToken);
}
