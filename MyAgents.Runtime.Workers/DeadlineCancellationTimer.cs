using System.Threading;

namespace MyAgents.Runtime.Workers;

/// <summary>
/// Cancels a <see cref="CancellationTokenSource"/> at an absolute deadline, re-arming the underlying
/// <see cref="TimeProvider"/> timer in safe intervals so deadlines beyond the platform timer range work.
/// </summary>
internal sealed class DeadlineCancellationTimer : IDisposable
{
    internal static readonly TimeSpan MaxTimerInterval = TimeSpan.FromDays(1);

    private readonly TimeProvider _timeProvider;
    private readonly DateTimeOffset _deadline;
    private readonly CancellationTokenSource _cancellation;
    private readonly ITimer _timer;
    private int _disposed;

    public DeadlineCancellationTimer(
        TimeProvider timeProvider,
        DateTimeOffset deadline,
        CancellationTokenSource cancellation)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _deadline = deadline;
        _cancellation = cancellation ?? throw new ArgumentNullException(nameof(cancellation));
        _timer = _timeProvider.CreateTimer(
            static state => ((DeadlineCancellationTimer)state!).OnTimer(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        try
        {
            Arm();
        }
        catch
        {
            _timer.Dispose();
            throw;
        }
    }

    internal static TimeSpan GetTimerDelay(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero)
            return TimeSpan.Zero;

        return remaining <= MaxTimerInterval ? remaining : MaxTimerInterval;
    }

    private void Arm()
    {
        var remaining = _deadline - _timeProvider.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            _cancellation.Cancel();
            return;
        }

        _timer.Change(GetTimerDelay(remaining), Timeout.InfiniteTimeSpan);
    }

    private void OnTimer()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            var remaining = _deadline - _timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                _cancellation.Cancel();
                return;
            }

            _timer.Change(GetTimerDelay(remaining), Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // The run finished and disposed the timer concurrently.
        }
        catch (Exception)
        {
            // If re-arming fails, cancel rather than risk overrunning the deadline.
            try
            {
                _cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The run finished concurrently.
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _timer.Dispose();
    }
}