using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0013 J2: an idle worker can wait on a backend notification instead of sleeping for the poll interval, so a
/// submitted run is claimed within milliseconds. Opt-in, and a broken listener must fall back to polling rather than
/// wedge the worker.
/// </summary>
public sealed class NotificationDispatchTests
{
    [Test]
    public async Task Worker_is_woken_by_the_notification_source_instead_of_sleeping_for_the_interval()
    {
        var inner = new InMemoryAgentRunBackend();
        var source = new ProbeNotificationSource(inner);
        var handler = new CountingHandler();
        var session = new WorkerSession(source, handler, new AgentRunWorkerOptions
        {
            MaxConcurrentRuns = 1,
            // A poll-only worker could not react sooner than this, so the assertion below is only satisfiable through
            // the notification path.
            IdlePollInterval = TimeSpan.FromSeconds(5),
            UseNotifications = true,
            WorkerId = "notify",
        });

        await using var _ = session;
        await session.StartAsync();

        // The worker is now waiting on the source; submitting wakes it.
        await source.WaitUntilWaitedAsync(TimeSpan.FromSeconds(5));
        var submitted = await source.SubmitAsync(new AgentRunRequest(handler.HandlerId, "{}"));

        var watch = Stopwatch.StartNew();
        while (handler.Completed == 0 && watch.Elapsed < TimeSpan.FromSeconds(3))
            await Task.Delay(10);
        watch.Stop();

        Assert.Multiple(() =>
        {
            Assert.That(handler.Completed, Is.EqualTo(1), "the submitted run was handled");
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(3)),
                "the worker reacted to the notification, not to the 5 s poll interval");
            Assert.That(source.WaitCount, Is.GreaterThan(0), "the worker waited on the notification source");
            Assert.That(source.LastNotifiedRunId, Is.EqualTo(submitted.RunId), "the notification named the submitted run");
        });
    }

    [Test]
    public async Task A_failing_notification_transport_falls_back_to_polling()
    {
        var inner = new InMemoryAgentRunBackend();
        var source = new ProbeNotificationSource(inner) { Fail = true };
        var handler = new CountingHandler();
        await using var session = new WorkerSession(source, handler, new AgentRunWorkerOptions
        {
            MaxConcurrentRuns = 1,
            IdlePollInterval = TimeSpan.FromMilliseconds(50),
            UseNotifications = true,
            WorkerId = "notify-fallback",
        });

        await session.StartAsync();
        await Task.Delay(200); // let the worker hit the failing wait at least once
        await inner.SubmitAsync(new AgentRunRequest(handler.HandlerId, "{}"));

        var watch = Stopwatch.StartNew();
        while (handler.Completed == 0 && watch.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(20);

        Assert.Multiple(() =>
        {
            Assert.That(source.WaitCount, Is.GreaterThan(0), "the worker tried the notification path");
            Assert.That(handler.Completed, Is.EqualTo(1), "polling still delivered the run");
        });
    }

    [Test]
    public async Task Notifications_are_off_by_default()
    {
        var inner = new InMemoryAgentRunBackend();
        var source = new ProbeNotificationSource(inner);
        var handler = new CountingHandler();
        await using var session = new WorkerSession(source, handler, new AgentRunWorkerOptions
        {
            MaxConcurrentRuns = 1,
            IdlePollInterval = TimeSpan.FromMilliseconds(50),
            WorkerId = "polling",
        });

        await session.StartAsync();
        await Task.Delay(200);
        await inner.SubmitAsync(new AgentRunRequest(handler.HandlerId, "{}"));

        var watch = Stopwatch.StartNew();
        while (handler.Completed == 0 && watch.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(20);

        Assert.Multiple(() =>
        {
            Assert.That(handler.Completed, Is.EqualTo(1), "the run was handled by polling");
            Assert.That(source.WaitCount, Is.Zero, "a worker without the option never waits on notifications");
        });
    }

    private sealed class CountingHandler : IAgentRunHandler
    {
        private int _completed;

        public string HandlerId => "notify-handler";

        public int Completed => Volatile.Read(ref _completed);

        public ValueTask<AgentRunHandlerResult> ExecuteAsync(
            AgentRunContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _completed);
            return ValueTask.FromResult(AgentRunHandlerResult.Completed("{\"ok\":true}"));
        }
    }

    /// <summary>Runs the shipped worker host over a backend, with no other hosted services.</summary>
    private sealed class WorkerSession : IAsyncDisposable
    {
        private readonly IHost _host;

        public WorkerSession(IAgentRunBackend backend, IAgentRunHandler handler, AgentRunWorkerOptions options)
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Services.AddSingleton(backend);
            builder.Services.AddSingleton(handler);
            builder.Services.AddMyAgentsRunWorker(configured =>
            {
                configured.MaxConcurrentRuns = options.MaxConcurrentRuns;
                configured.WorkerId = options.WorkerId;
                configured.IdlePollInterval = options.IdlePollInterval;
                configured.LeaseDuration = TimeSpan.FromSeconds(30);
                configured.LeaseRenewalInterval = TimeSpan.FromSeconds(10);
                configured.UseNotifications = options.UseNotifications;
            });
            _host = builder.Build();
        }

        public Task StartAsync() => _host.StartAsync();

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    /// <summary>
    /// Delegates every backend call and adds the notification capability: it signals when a run is submitted, and
    /// reports how often the worker waited on it.
    /// </summary>
    private sealed class ProbeNotificationSource(IAgentRunBackend inner)
        : IAgentRunBackend, IAgentRunNotificationSource
    {
        private readonly SemaphoreSlim _signal = new(0);
        private int _waitCount;

        public bool Fail { get; init; }

        public int WaitCount => Volatile.Read(ref _waitCount);

        public string? LastNotifiedRunId { get; private set; }

        public async ValueTask<bool> WaitForRunAvailableAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _waitCount);
            if (Fail)
                throw new InvalidOperationException("listener is down");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            try
            {
                await _signal.WaitAsync(cts.Token);
                return true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        public async Task WaitUntilWaitedAsync(TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (WaitCount == 0 && watch.Elapsed < timeout)
                await Task.Delay(10);
        }

        public async ValueTask<AgentRunSubmission> SubmitAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            var submission = await inner.SubmitAsync(request, cancellationToken);
            LastNotifiedRunId = submission.RunId;
            _signal.Release();
            return submission;
        }

        public ValueTask<AgentRunRecord?> GetAsync(string runId, CancellationToken cancellationToken = default)
            => inner.GetAsync(runId, cancellationToken);

        public ValueTask<AgentRunLease?> ClaimAsync(string workerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => inner.ClaimAsync(workerId, leaseDuration, cancellationToken);

        public ValueTask<AgentRunLease?> ClaimAsync(string workerId, TimeSpan leaseDuration, AgentRunClaimFilter? filter, CancellationToken cancellationToken = default)
            => inner.ClaimAsync(workerId, leaseDuration, filter, cancellationToken);

        public ValueTask<AgentRunLeaseRenewal> RenewLeaseAsync(AgentRunLease lease, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => inner.RenewLeaseAsync(lease, leaseDuration, cancellationToken);

        public ValueTask<bool> SaveCheckpointAsync(AgentRunLease lease, string checkpointJson, CancellationToken cancellationToken = default)
            => inner.SaveCheckpointAsync(lease, checkpointJson, cancellationToken);

        public ValueTask<bool> CompleteAsync(AgentRunLease lease, string? outputJson = null, CancellationToken cancellationToken = default)
            => inner.CompleteAsync(lease, outputJson, cancellationToken);

        public ValueTask<bool> WaitForInputAsync(AgentRunLease lease, string checkpointJson, string pendingInputDescription, CancellationToken cancellationToken = default)
            => inner.WaitForInputAsync(lease, checkpointJson, pendingInputDescription, cancellationToken);

        public ValueTask<bool> ResumeAsync(string runId, string resumeInputJson, CancellationToken cancellationToken = default)
            => inner.ResumeAsync(runId, resumeInputJson, cancellationToken);

        public ValueTask<bool> RetryAsync(AgentRunLease lease, AgentRunFailure failure, TimeSpan retryDelay, CancellationToken cancellationToken = default)
            => inner.RetryAsync(lease, failure, retryDelay, cancellationToken);

        public ValueTask<bool> FailAsync(AgentRunLease lease, AgentRunFailure failure, CancellationToken cancellationToken = default)
            => inner.FailAsync(lease, failure, cancellationToken);

        public ValueTask<bool> CancelAsync(string runId, CancellationToken cancellationToken = default)
            => inner.CancelAsync(runId, cancellationToken);
    }
}
