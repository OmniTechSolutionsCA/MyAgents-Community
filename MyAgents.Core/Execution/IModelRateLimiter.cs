using System.Collections.Concurrent;

namespace MyAgents.Core.Execution;

/// <summary>
/// Controls concurrent and rate-limited access to an AI model across parallel agents.
/// </summary>
public interface IModelRateLimiter
{
    /// <summary>
    /// Acquires a rate-limit permit for <paramref name="modelId"/>, waiting if necessary.
    /// Disposing the returned handle releases any concurrency slot held for the call.
    /// </summary>
    ValueTask<IAsyncDisposable> AcquireAsync(
        string modelId,
        int estimatedTokens = 0,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// In-process concurrency + requests-per-minute (RPM) limiter for <see cref="IModelRateLimiter"/>.
/// </summary>
public sealed class TokenBucketModelRateLimiter : IModelRateLimiter, IDisposable
{
    private readonly int _maxConcurrentPerModel;
    private readonly int _requestsPerMinute;
    private readonly ConcurrentDictionary<string, ModelBucket> _buckets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates a rate limiter with per-model concurrency and RPM caps.</summary>
    public TokenBucketModelRateLimiter(int maxConcurrentPerModel = 8, int requestsPerMinute = 120)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentPerModel);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestsPerMinute);
        _maxConcurrentPerModel = maxConcurrentPerModel;
        _requestsPerMinute = requestsPerMinute;
    }

    /// <inheritdoc />
    public async ValueTask<IAsyncDisposable> AcquireAsync(
        string modelId,
        int estimatedTokens = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        var bucket = _buckets.GetOrAdd(modelId, _ => new ModelBucket(_maxConcurrentPerModel, _requestsPerMinute));
        await bucket.AcquireAsync(cancellationToken).ConfigureAwait(false);
        return new ReleaseHandle(bucket);
    }

    private sealed class ModelBucket(int maxConcurrent, int requestsPerMinute) : IDisposable
    {
        private readonly SemaphoreSlim _concurrency = new(maxConcurrent, maxConcurrent);
        private readonly Queue<DateTimeOffset> _timestamps = new();
        private readonly Lock _gate = new();

        public async ValueTask AcquireAsync(CancellationToken cancellationToken)
        {
            await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                while (true)
                {
                    TimeSpan wait = TimeSpan.Zero;
                    lock (_gate)
                    {
                        var now = DateTimeOffset.UtcNow;
                        var cutoff = now.AddMinutes(-1);
                        while (_timestamps.Count > 0 && _timestamps.Peek() <= cutoff)
                            _timestamps.Dequeue();

                        if (_timestamps.Count < requestsPerMinute)
                        {
                            _timestamps.Enqueue(now);
                            return;
                        }

                        wait = _timestamps.Peek() - cutoff;
                    }

                    if (wait > TimeSpan.Zero)
                        await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                _concurrency.Release();
                throw;
            }
        }

        public void Release() => _concurrency.Release();

        public void Dispose() => _concurrency.Dispose();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var bucket in _buckets.Values)
            bucket.Dispose();
    }

    private sealed class ReleaseHandle(ModelBucket bucket) : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                bucket.Release();
            return ValueTask.CompletedTask;
        }
    }
}
