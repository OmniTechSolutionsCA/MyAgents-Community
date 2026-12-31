using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using MyAgents.Testing;

namespace MyAgents.Tests;

/// <summary>
/// Regression coverage for run deadlines that exceed the platform cancellation-timer range.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
[NonParallelizable]
public sealed class WorkerDeadlineTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Test]
    [Ignore("Defect #226: a deadline beyond the platform timer range strands the claim.")]
    public async Task LongDeadline_StartsHandlerAndSucceeds()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var backend = new InMemoryAgentRunBackend(clock);
        var submission = await backend.SubmitAsync(new AgentRunRequest(
            "long-deadline",
            "{}",
            Deadline: clock.GetUtcNow().AddDays(60)));
        var handler = new DelegatingHandler(
            "long-deadline",
            _ => ValueTask.FromResult(AgentRunHandlerResult.Completed("{\"ok\":true}")));

        using var host = BuildHost(backend, handler, clock);
        await host.StartAsync();
        AgentRunRecord record;
        try
        {
            record = await WaitForStatusAsync(
                backend,
                submission.RunId,
                static candidate => candidate.Status is AgentRunStatus.Succeeded
                    or AgentRunStatus.Failed
                    or AgentRunStatus.Cancelled
                    or AgentRunStatus.DeadlineExceeded,
                TimeSpan.FromSeconds(5));
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.Multiple(() =>
        {
            Assert.That(record.Status, Is.EqualTo(AgentRunStatus.Succeeded));
            Assert.That(record.OutputJson, Is.EqualTo("{\"ok\":true}"));
            Assert.That(handler.Attempts, Is.EqualTo(1));
        });
    }

    [Test]
    [Ignore("Defect #226: a long-deadline run never starts, so its deadline cannot be enforced.")]
    public async Task LongDeadline_TimerRearmsAndCancelsAtDeadline()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var backend = new InMemoryAgentRunBackend(clock);
        var submission = await backend.SubmitAsync(new AgentRunRequest(
            "long-deadline-enforced",
            "{}",
            Deadline: clock.GetUtcNow().AddDays(60)));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegatingHandler("long-deadline-enforced", async cancellationToken =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return AgentRunHandlerResult.Completed("{\"late\":true}");
        });

        using var host = BuildHost(backend, handler, clock);
        await host.StartAsync();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            clock.Advance(TimeSpan.FromDays(59));
            var beforeDeadline = await backend.GetAsync(submission.RunId);
            Assert.That(beforeDeadline!.Status, Is.EqualTo(AgentRunStatus.Leased));
            Assert.That(clock.TimerFireCount, Is.GreaterThanOrEqualTo(1), "The long timer must re-arm.");

            clock.Advance(TimeSpan.FromDays(1));
            var record = await WaitForStatusAsync(
                backend,
                submission.RunId,
                static candidate => candidate.Status is AgentRunStatus.DeadlineExceeded,
                TimeSpan.FromSeconds(5));

            Assert.That(record.Status, Is.EqualTo(AgentRunStatus.DeadlineExceeded));
            Assert.That(handler.Attempts, Is.EqualTo(1));
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Test]
    [Ignore("Defect #226: timer initialization failure leaves the claim leased.")]
    public async Task DeadlineTimerInitializationFailure_DoesNotStrandClaim()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var backend = new InMemoryAgentRunBackend(clock);
        var submission = await backend.SubmitAsync(new AgentRunRequest(
            "timer-failure",
            "{}",
            Deadline: clock.GetUtcNow().AddDays(60)));
        var handler = new DelegatingHandler(
            "timer-failure",
            _ => ValueTask.FromResult(AgentRunHandlerResult.Completed("{\"unexpected\":true}")));
        var throwingClock = new ThrowingTimerProvider(clock.GetUtcNow());

        using var host = BuildHost(backend, handler, throwingClock);
        await host.StartAsync();
        AgentRunRecord record;
        try
        {
            record = await WaitForStatusAsync(
                backend,
                submission.RunId,
                static candidate => candidate.Status is AgentRunStatus.RetryScheduled
                    or AgentRunStatus.Failed
                    or AgentRunStatus.Cancelled
                    or AgentRunStatus.DeadlineExceeded,
                TimeSpan.FromSeconds(5));
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.Multiple(() =>
        {
            Assert.That(record.Status, Is.EqualTo(AgentRunStatus.RetryScheduled));
            Assert.That(record.FailureCode, Is.EqualTo("deadline_timer_failed"));
            Assert.That(handler.Attempts, Is.Zero);
        });
    }

    [Test]
    public async Task NoDeadline_DoesNotCreateTimer()
    {
        var clock = new ManualTimeProvider(Start);
        var backend = new InMemoryAgentRunBackend(clock);
        var submission = await backend.SubmitAsync(new AgentRunRequest("no-deadline", "{}"));
        var handler = new DelegatingHandler(
            "no-deadline",
            _ => ValueTask.FromResult(AgentRunHandlerResult.Completed("{\"ok\":true}")));

        using var host = BuildHost(backend, handler, clock);
        await host.StartAsync();
        AgentRunRecord record;
        try
        {
            record = await WaitForStatusAsync(
                backend,
                submission.RunId,
                static candidate => candidate.Status is AgentRunStatus.Succeeded,
                TimeSpan.FromSeconds(5));
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.Multiple(() =>
        {
            Assert.That(record.Status, Is.EqualTo(AgentRunStatus.Succeeded));
            Assert.That(clock.TimerCount, Is.Zero);
        });
    }

    [Test]
    public async Task ShortDeadline_IsEnforced()
    {
        var backend = new InMemoryAgentRunBackend(TimeProvider.System);
        var submission = await backend.SubmitAsync(new AgentRunRequest(
            "short-deadline",
            "{}",
            Deadline: DateTimeOffset.UtcNow.AddSeconds(1)));
        var handler = new DelegatingHandler("short-deadline", async cancellationToken =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return AgentRunHandlerResult.Completed("{\"late\":true}");
        });

        using var host = BuildHost(backend, handler, TimeProvider.System);
        await host.StartAsync();
        try
        {
            var record = await WaitForStatusAsync(
                backend,
                submission.RunId,
                static candidate => candidate.Status is AgentRunStatus.DeadlineExceeded,
                TimeSpan.FromSeconds(10));

            Assert.That(record.Status, Is.EqualTo(AgentRunStatus.DeadlineExceeded));
            Assert.That(handler.Attempts, Is.EqualTo(1));
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private static IHost BuildHost(IAgentRunBackend backend, IAgentRunHandler handler, TimeProvider clock)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(backend);
        builder.Services.AddSingleton(handler);
        builder.Services.AddSingleton(clock);
        builder.Services.AddMyAgentsRunWorker(options =>
        {
            options.MaxConcurrentRuns = 1;
            options.IdlePollInterval = TimeSpan.FromMilliseconds(20);
            options.LeaseDuration = TimeSpan.FromDays(365);
            options.LeaseRenewalInterval = TimeSpan.FromDays(1);
            options.BaseRetryDelay = TimeSpan.FromMilliseconds(20);
            options.MaximumRetryDelay = TimeSpan.FromMilliseconds(50);
        });

        return builder.Build();
    }

    private static async Task<AgentRunRecord> WaitForStatusAsync(
        IAgentRunBackend backend,
        string runId,
        Func<AgentRunRecord, bool> predicate,
        TimeSpan timeout)
    {
        var giveUpAt = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < giveUpAt)
        {
            var record = await backend.GetAsync(runId).ConfigureAwait(false);
            if (record is not null && predicate(record))
                return record;

            await Task.Delay(TimeSpan.FromMilliseconds(10)).ConfigureAwait(false);
        }

        var last = await backend.GetAsync(runId).ConfigureAwait(false);
        Assert.Fail(
            $"Run '{runId}' did not reach the expected state within {timeout}; last status was {last?.Status}.");
        throw new InvalidOperationException();
    }

    private sealed class DelegatingHandler(
        string handlerId,
        Func<CancellationToken, ValueTask<AgentRunHandlerResult>> execute) : IAgentRunHandler
    {
        private int _attempts;

        public string HandlerId => handlerId;

        public int Attempts => Volatile.Read(ref _attempts);

        public ValueTask<AgentRunHandlerResult> ExecuteAsync(
            AgentRunContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _attempts);
            return execute(cancellationToken);
        }
    }

    private sealed class ThrowingTimerProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period) =>
            throw new InvalidOperationException("Timer unavailable.");
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private readonly object _sync = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _utcNow = initialUtc;
        private int _timerCount;
        private int _timerFireCount;

        public int TimerCount => Volatile.Read(ref _timerCount);

        public int TimerFireCount => Volatile.Read(ref _timerFireCount);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_sync)
                return _utcNow;
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            Interlocked.Increment(ref _timerCount);
            var timer = new ManualTimer(this, callback, state);
            lock (_sync)
                _timers.Add(timer);

            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            var target = GetUtcNow() + delta;
            while (true)
            {
                ManualTimer timer;
                lock (_sync)
                {
                    var next = _timers
                        .Where(candidate => !candidate.Disposed
                            && candidate.DueAt is not null
                            && candidate.DueAt.Value <= target)
                        .OrderBy(candidate => candidate.DueAt)
                        .FirstOrDefault();
                    if (next is null)
                    {
                        _utcNow = target;
                        return;
                    }

                    _utcNow = next.DueAt!.Value;
                    next.DueAt = next.Period == Timeout.InfiniteTimeSpan
                        ? null
                        : _utcNow + next.Period;
                    timer = next;
                }

                timer.Fire();
            }
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? DueAt { get; set; }

            public TimeSpan Period { get; private set; } = Timeout.InfiniteTimeSpan;

            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (dueTime < TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
                    throw new ArgumentOutOfRangeException(nameof(dueTime));
                if (period < TimeSpan.Zero && period != Timeout.InfiniteTimeSpan)
                    throw new ArgumentOutOfRangeException(nameof(period));

                lock (owner._sync)
                {
                    if (Disposed)
                        return false;

                    DueAt = dueTime == Timeout.InfiniteTimeSpan
                        ? null
                        : owner.GetUtcNow() + dueTime;
                    Period = period;
                    return true;
                }
            }

            public void Fire()
            {
                Interlocked.Increment(ref owner._timerFireCount);
                callback(state);
            }

            public void Dispose()
            {
                lock (owner._sync)
                {
                    Disposed = true;
                    DueAt = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}