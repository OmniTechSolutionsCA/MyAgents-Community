using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using MyAgents.Testing;

namespace MyAgents.Tests;

/// <summary>
/// Durable worker outcome telemetry: counters must describe committed backend transitions, not handler intentions.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
[NonParallelizable]
public sealed class WorkerTelemetryTests
{
    private static string NewHandlerId() => "telemetry-" + Guid.NewGuid().ToString("N");

    [Test]
    [Ignore("Defect #227: worker emits completion after the backend rejects the transition.")]
    public async Task WorkerTelemetry_RejectedCompletion_DoesNotEmitCompleted()
    {
        var handlerId = NewHandlerId();
        var inner = new InMemoryAgentRunBackend();
        var backend = new ControlledBackend(inner) { CompleteBehavior = TransitionBehavior.Reject };
        var handler = new DelegateHandler(handlerId, _ => ValueTask.FromResult(AgentRunHandlerResult.Completed("{}")));
        await backend.SubmitAsync(new AgentRunRequest(handlerId, "{}"));

        using var capture = new MetricCapture(handlerId);
        using var host = BuildHost(backend, handler);
        await host.StartAsync();
        try
        {
            await backend.TransitionAttempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(100);
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.That(capture.Count("agent.run.completed"), Is.Zero);
    }

    [Test]
    [Ignore("Defect #227: worker emits completion after the run is superseded by a terminal failure.")]
    public async Task WorkerTelemetry_SupersededCompletion_DoesNotEmitCompleted()
    {
        var handlerId = NewHandlerId();
        var inner = new InMemoryAgentRunBackend();
        var backend = new ControlledBackend(inner) { CompleteBehavior = TransitionBehavior.Supersede };
        var handler = new DelegateHandler(handlerId, _ => ValueTask.FromResult(AgentRunHandlerResult.Completed("{}")));
        var submission = await backend.SubmitAsync(new AgentRunRequest(handlerId, "{}"));

        using var capture = new MetricCapture(handlerId);
        using var host = BuildHost(backend, handler);
        await host.StartAsync();
        try
        {
            await backend.TransitionAttempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(100);
        }
        finally
        {
            await host.StopAsync();
        }

        var record = await inner.GetAsync(submission.RunId);
        Assert.That(record!.Status, Is.EqualTo(AgentRunStatus.Failed));
        Assert.That(capture.Count("agent.run.completed"), Is.Zero);
    }

    [Test]
    [Ignore("Defect #227: worker emits waiting-for-input after the backend rejects the transition.")]
    public async Task WorkerTelemetry_RejectedWaiting_DoesNotEmitWaiting()
    {
        var handlerId = NewHandlerId();
        var inner = new InMemoryAgentRunBackend();
        var backend = new ControlledBackend(inner) { WaitBehavior = TransitionBehavior.Reject };
        var handler = new DelegateHandler(handlerId, _ => ValueTask.FromResult(
            AgentRunHandlerResult.WaitingForInput("{}", "need input")));
        await backend.SubmitAsync(new AgentRunRequest(handlerId, "{}"));

        using var capture = new MetricCapture(handlerId);
        using var host = BuildHost(backend, handler);
        await host.StartAsync();
        try
        {
            await backend.TransitionAttempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(100);
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.That(capture.Count("agent.run.waiting_for_input"), Is.Zero);
    }

    [Test]
    [Ignore("Defect #227: worker emits waiting-for-input after the run is superseded by a terminal failure.")]
    public async Task WorkerTelemetry_SupersededWaiting_DoesNotEmitWaiting()
    {
        var handlerId = NewHandlerId();
        var inner = new InMemoryAgentRunBackend();
        var backend = new ControlledBackend(inner) { WaitBehavior = TransitionBehavior.Supersede };
        var handler = new DelegateHandler(handlerId, _ => ValueTask.FromResult(
            AgentRunHandlerResult.WaitingForInput("{}", "need input")));
        var submission = await backend.SubmitAsync(new AgentRunRequest(handlerId, "{}"));

        using var capture = new MetricCapture(handlerId);
        using var host = BuildHost(backend, handler);
        await host.StartAsync();
        try
        {
            await backend.TransitionAttempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(100);
        }
        finally
        {
            await host.StopAsync();
        }

        var record = await inner.GetAsync(submission.RunId);
        Assert.That(record!.Status, Is.EqualTo(AgentRunStatus.Failed));
        Assert.That(capture.Count("agent.run.waiting_for_input"), Is.Zero);
    }

    [Test]
    [Ignore("Defect #228: worker does not emit agent.run.failed for a confirmed terminal failure.")]
    public async Task WorkerTelemetry_TerminalFailure_EmitsFailedOnce()
    {
        var handlerId = NewHandlerId();
        var backend = new InMemoryAgentRunBackend();
        var handler = new DelegateHandler(handlerId, _ => throw new InvalidOperationException("boom"));
        var submission = await backend.SubmitAsync(new AgentRunRequest(handlerId, "{}", MaxAttempts: 1));

        using var capture = new MetricCapture(handlerId);
        using var host = BuildHost(backend, handler);
        await host.StartAsync();
        try
        {
            var record = await WaitForStatusAsync(backend, submission.RunId, AgentRunStatus.Failed);
            Assert.That(record.FailureCode, Is.EqualTo("handler_failed"));
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.That(capture.Count("agent.run.failed"), Is.EqualTo(1));
    }

    [Test]
    [Ignore("Defect #228: worker does not emit agent.run.retried for a committed retry transition.")]
    public async Task WorkerTelemetry_RetryThenSuccess_EmitsCommittedOutcomes()
    {
        var handlerId = NewHandlerId();
        var backend = new InMemoryAgentRunBackend();
        var handler = new DelegateHandler(handlerId, attempt => attempt == 1
            ? throw new InvalidOperationException("boom")
            : ValueTask.FromResult(AgentRunHandlerResult.Completed("{}")));
        var submission = await backend.SubmitAsync(new AgentRunRequest(handlerId, "{}", MaxAttempts: 2));

        using var capture = new MetricCapture(handlerId);
        using var host = BuildHost(backend, handler);
        await host.StartAsync();
        try
        {
            await WaitForStatusAsync(backend, submission.RunId, AgentRunStatus.Succeeded);
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.That(capture.Count("agent.run.retried"), Is.EqualTo(1));
        Assert.That(capture.Count("agent.run.completed"), Is.EqualTo(1));
    }

    [Test]
    public async Task WorkerTelemetry_RejectedRetry_DoesNotEmitRetried()
    {
        var handlerId = NewHandlerId();
        var inner = new InMemoryAgentRunBackend();
        var backend = new ControlledBackend(inner) { RetryBehavior = TransitionBehavior.Reject };
        var handler = new DelegateHandler(handlerId, _ => throw new InvalidOperationException("boom"));
        await backend.SubmitAsync(new AgentRunRequest(handlerId, "{}", MaxAttempts: 2));

        using var capture = new MetricCapture(handlerId);
        using var host = BuildHost(backend, handler);
        await host.StartAsync();
        try
        {
            await backend.TransitionAttempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(100);
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.That(capture.Count("agent.run.retried"), Is.Zero);
    }

    [Test]
    public async Task WorkerTelemetry_NormalCompletion_EmitsCompletedOnce()
    {
        var handlerId = NewHandlerId();
        var backend = new InMemoryAgentRunBackend();
        var handler = new DelegateHandler(handlerId, _ => ValueTask.FromResult(AgentRunHandlerResult.Completed("{}")));
        var submission = await backend.SubmitAsync(new AgentRunRequest(handlerId, "{}"));

        using var capture = new MetricCapture(handlerId);
        using var host = BuildHost(backend, handler);
        await host.StartAsync();
        try
        {
            await WaitForStatusAsync(backend, submission.RunId, AgentRunStatus.Succeeded);
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.That(capture.Count("agent.run.completed"), Is.EqualTo(1));
        Assert.That(capture.Count("agent.run.waiting_for_input"), Is.Zero);
    }

    [Test]
    public async Task WorkerTelemetry_NormalWaiting_EmitsWaitingOnce()
    {
        var handlerId = NewHandlerId();
        var backend = new InMemoryAgentRunBackend();
        var handler = new DelegateHandler(handlerId, _ => ValueTask.FromResult(
            AgentRunHandlerResult.WaitingForInput("{}", "need input")));
        var submission = await backend.SubmitAsync(new AgentRunRequest(handlerId, "{}"));

        using var capture = new MetricCapture(handlerId);
        using var host = BuildHost(backend, handler);
        await host.StartAsync();
        try
        {
            await WaitForStatusAsync(backend, submission.RunId, AgentRunStatus.WaitingForInput);
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.That(capture.Count("agent.run.waiting_for_input"), Is.EqualTo(1));
        Assert.That(capture.Count("agent.run.completed"), Is.Zero);
    }

    private static IHost BuildHost(IAgentRunBackend backend, IAgentRunHandler handler)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(backend);
        builder.Services.AddSingleton(handler);
        builder.Services.AddMyAgentsRunWorker(options =>
        {
            options.MaxConcurrentRuns = 1;
            options.IdlePollInterval = TimeSpan.FromMilliseconds(10);
            options.LeaseDuration = TimeSpan.FromSeconds(30);
            options.LeaseRenewalInterval = TimeSpan.FromSeconds(10);
            options.BaseRetryDelay = TimeSpan.FromMilliseconds(20);
            options.MaximumRetryDelay = TimeSpan.FromMilliseconds(50);
        });
        return builder.Build();
    }

    private static async Task<AgentRunRecord> WaitForStatusAsync(
        IAgentRunBackend backend,
        string runId,
        params AgentRunStatus[] statuses)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var record = await backend.GetAsync(runId);
            if (record is not null && statuses.Contains(record.Status))
                return record;
            await Task.Delay(20);
        }

        Assert.Fail($"Run '{runId}' did not reach {string.Join(", ", statuses)} within 10 seconds.");
        throw new InvalidOperationException();
    }

    private sealed class DelegateHandler(string handlerId, Func<int, ValueTask<AgentRunHandlerResult>> execute) : IAgentRunHandler
    {
        private int _attempts;

        public string HandlerId => handlerId;

        public ValueTask<AgentRunHandlerResult> ExecuteAsync(
            AgentRunContext context,
            CancellationToken cancellationToken = default) =>
            execute(Interlocked.Increment(ref _attempts));
    }

    private sealed class MetricCapture : IDisposable
    {
        private readonly string _handlerId;
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(string Name, long Value)> _samples = new();

        public MetricCapture(string handlerId)
        {
            _handlerId = handlerId;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == MyAgentsTelemetry.MeterName)
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag.Key == "agent.handler_id" && Equals(tag.Value, _handlerId))
                        _samples.Enqueue((instrument.Name, value));
                }
            });
            _listener.Start();
        }

        public long Count(string name) => _samples.Where(sample => sample.Name == name).Sum(sample => sample.Value);

        public void Dispose() => _listener.Dispose();
    }

    private enum TransitionBehavior
    {
        Delegate,
        Reject,
        Supersede,
    }

    private sealed class ControlledBackend(IAgentRunBackend inner) : IAgentRunBackend
    {
        public TransitionBehavior CompleteBehavior { get; init; }
        public TransitionBehavior WaitBehavior { get; init; }
        public TransitionBehavior RetryBehavior { get; init; }
        public TaskCompletionSource TransitionAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<AgentRunSubmission> SubmitAsync(AgentRunRequest request, CancellationToken cancellationToken = default) =>
            inner.SubmitAsync(request, cancellationToken);

        public ValueTask<AgentRunRecord?> GetAsync(string runId, CancellationToken cancellationToken = default) =>
            inner.GetAsync(runId, cancellationToken);

        public ValueTask<AgentRunLease?> ClaimAsync(string workerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default) =>
            inner.ClaimAsync(workerId, leaseDuration, cancellationToken);

        public ValueTask<AgentRunLease?> ClaimAsync(
            string workerId,
            TimeSpan leaseDuration,
            AgentRunClaimFilter? filter,
            CancellationToken cancellationToken = default) =>
            inner.ClaimAsync(workerId, leaseDuration, filter, cancellationToken);

        public ValueTask<AgentRunLeaseRenewal> RenewLeaseAsync(
            AgentRunLease lease,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default) =>
            inner.RenewLeaseAsync(lease, leaseDuration, cancellationToken);

        public ValueTask<bool> SaveCheckpointAsync(
            AgentRunLease lease,
            string checkpointJson,
            CancellationToken cancellationToken = default) =>
            inner.SaveCheckpointAsync(lease, checkpointJson, cancellationToken);

        public async ValueTask<bool> CompleteAsync(
            AgentRunLease lease,
            string? outputJson = null,
            CancellationToken cancellationToken = default) =>
            await ApplyAsync(CompleteBehavior, () => inner.CompleteAsync(lease, outputJson, cancellationToken), () => inner.FailAsync(
                lease,
                new AgentRunFailure("superseded", "The run was superseded.", Retryable: false),
                cancellationToken));

        public async ValueTask<bool> WaitForInputAsync(
            AgentRunLease lease,
            string checkpointJson,
            string pendingInputDescription,
            CancellationToken cancellationToken = default) =>
            await ApplyAsync(WaitBehavior, () => inner.WaitForInputAsync(lease, checkpointJson, pendingInputDescription, cancellationToken), () => inner.FailAsync(
                lease,
                new AgentRunFailure("superseded", "The run was superseded.", Retryable: false),
                cancellationToken));

        public ValueTask<bool> ResumeAsync(
            string runId,
            string resumeInputJson,
            CancellationToken cancellationToken = default) =>
            inner.ResumeAsync(runId, resumeInputJson, cancellationToken);

        public async ValueTask<bool> RetryAsync(
            AgentRunLease lease,
            AgentRunFailure failure,
            TimeSpan retryDelay,
            CancellationToken cancellationToken = default) =>
            await ApplyAsync(RetryBehavior, () => inner.RetryAsync(lease, failure, retryDelay, cancellationToken), () => inner.FailAsync(
                lease,
                new AgentRunFailure("superseded", "The run was superseded.", Retryable: false),
                cancellationToken));

        public ValueTask<bool> FailAsync(
            AgentRunLease lease,
            AgentRunFailure failure,
            CancellationToken cancellationToken = default) =>
            inner.FailAsync(lease, failure, cancellationToken);

        public ValueTask<bool> CancelAsync(string runId, CancellationToken cancellationToken = default) =>
            inner.CancelAsync(runId, cancellationToken);

        private async ValueTask<bool> ApplyAsync(
            TransitionBehavior behavior,
            Func<ValueTask<bool>> commit,
            Func<ValueTask<bool>> supersede)
        {
            if (behavior == TransitionBehavior.Delegate)
                return await commit();

            if (behavior == TransitionBehavior.Supersede)
                await supersede();

            TransitionAttempted.TrySetResult();
            return false;
        }
    }
}