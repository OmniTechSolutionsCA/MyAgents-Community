using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using MyAgents.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyAgents.Core.Execution;
using MyAgents.Core.Environments;
using MyAgents.Core.Security;

namespace MyAgents.Runtime.Workers;

internal sealed partial class AgentRunWorkerService : BackgroundService
{
    private readonly IAgentRunBackend _backend;
    private readonly Dictionary<string, IAgentRunHandler> _handlers;
    private readonly AgentRunWorkerOptions _options;
    private readonly ILogger<AgentRunWorkerService> _logger;
    private readonly IAgentTenantContextAccessor? _tenantContextAccessor;
    private readonly ExecutionEnvironmentCoordinator? _environmentCoordinator;
    private readonly TimeProvider _timeProvider;
    private readonly string _workerId;

    public AgentRunWorkerService(
        IAgentRunBackend backend,
        IEnumerable<IAgentRunHandler> handlers,
        IOptions<AgentRunWorkerOptions> options,
        ILogger<AgentRunWorkerService> logger,
        IAgentTenantContextAccessor? tenantContextAccessor = null,
        ExecutionEnvironmentCoordinator? environmentCoordinator = null,
        TimeProvider? timeProvider = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        ArgumentNullException.ThrowIfNull(handlers);
        ArgumentNullException.ThrowIfNull(options);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _tenantContextAccessor = tenantContextAccessor;
        _environmentCoordinator = environmentCoordinator;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _options = options.Value;
        ValidateOptions(_options);

        var handlerMap = new Dictionary<string, IAgentRunHandler>(StringComparer.Ordinal);
        foreach (var handler in handlers)
        {
            ArgumentNullException.ThrowIfNull(handler);
            ArgumentException.ThrowIfNullOrWhiteSpace(handler.HandlerId);
            if (!handlerMap.TryAdd(handler.HandlerId, handler))
                throw new InvalidOperationException($"More than one run handler is registered with ID '{handler.HandlerId}'.");
        }

        _handlers = handlerMap;
        _workerId = string.IsNullOrWhiteSpace(_options.WorkerId)
            ? $"{Environment.MachineName}:{Guid.NewGuid():N}"
            : _options.WorkerId;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workerLoops = new Task[_options.MaxConcurrentRuns];
        for (var index = 0; index < workerLoops.Length; index++)
            workerLoops[index] = RunWorkerLoopAsync($"{_workerId}:{index}", stoppingToken);

        await Task.WhenAll(workerLoops).ConfigureAwait(false);
    }

    private async Task RunWorkerLoopAsync(string workerId, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var claimFilter = _handlers.Count > 0 || _options.ScopeKey is not null
                    ? new AgentRunClaimFilter(
                        HandlerIds: _handlers.Count > 0 ? _handlers.Keys.ToArray() : null,
                        ScopeKey: _options.ScopeKey)
                    : null;

                var lease = await _backend.ClaimAsync(
                    workerId,
                    _options.LeaseDuration,
                    claimFilter,
                    stoppingToken).ConfigureAwait(false);

                if (lease is null)
                {
                    await WaitForWorkAsync(stoppingToken).ConfigureAwait(false);
                    continue;
                }

                await ExecuteLeaseAsync(lease, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                LogWorkerLoopFailed(_logger, exception.GetType().Name);
                await Task.Delay(_options.IdlePollInterval, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Idle wait between claim attempts. With notifications enabled (RFC 0013 J2) a backend that can signal work wakes
    /// the worker immediately; the poll interval stays the floor, so a missed notification costs one poll, not a stall.
    /// </summary>
    private async Task WaitForWorkAsync(CancellationToken stoppingToken)
    {
        if (_options.UseNotifications && _backend is IAgentRunNotificationSource source)
        {
            try
            {
                await source.WaitForRunAvailableAsync(_options.IdlePollInterval, stoppingToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // A broken listener must not wedge the worker: fall back to the poll interval for this iteration.
                LogNotificationWaitFailed(_logger, exception.GetType().Name);
            }
        }

        await Task.Delay(_options.IdlePollInterval, stoppingToken).ConfigureAwait(false);
    }

    private async Task ExecuteLeaseAsync(AgentRunLease lease, CancellationToken stoppingToken)
    {
        var runStarted = Stopwatch.GetTimestamp();
        if (!_handlers.TryGetValue(lease.Request.HandlerId, out var handler))
        {
            var failed = await _backend.FailAsync(
                lease,
                new AgentRunFailure("handler_not_found", "No handler is registered for this run.", Retryable: false),
                stoppingToken).ConfigureAwait(false);
            if (failed)
                await EmitCommittedOutcomeAsync(lease, runStarted, stoppingToken).ConfigureAwait(false);
            return;
        }

        using var executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        DeadlineCancellationTimer? deadlineTimer = null;
        if (lease.Request.Deadline is { } deadline)
        {
            var remaining = deadline - _timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                var failed = await _backend.FailAsync(
                    lease,
                    new AgentRunFailure("deadline_exceeded", "The run deadline elapsed before execution.", Retryable: false),
                    stoppingToken).ConfigureAwait(false);
                if (failed)
                    await EmitCommittedOutcomeAsync(lease, runStarted, stoppingToken).ConfigureAwait(false);
                return;
            }

            try
            {
                deadlineTimer = new DeadlineCancellationTimer(_timeProvider, deadline, executionCancellation);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogDeadlineTimerFailed(_logger, lease.Request.HandlerId, lease.RunId, exception.GetType().Name);
                var retried = await _backend.RetryAsync(
                    lease,
                    new AgentRunFailure(
                        "deadline_timer_failed",
                        "The run deadline cancellation timer could not be initialized.",
                        Retryable: true),
                    ComputeRetryDelay(lease.Attempt),
                    stoppingToken).ConfigureAwait(false);
                if (retried)
                    await EmitCommittedOutcomeAsync(lease, runStarted, stoppingToken).ConfigureAwait(false);
                return;
            }
        }

        var handlerTag = new KeyValuePair<string, object?>("agent.handler_id", lease.Request.HandlerId);
        MyAgentsTelemetry.RunsClaimed.Add(1, handlerTag);
        using var runActivity = MyAgentsTelemetry.ActivitySource.StartActivity("agent.run");
        runActivity?.SetTag("agent.run_id", lease.RunId);
        runActivity?.SetTag("agent.handler_id", lease.Request.HandlerId);

        var stopReason = 0;
        using var heartbeatCancellation = CancellationTokenSource.CreateLinkedTokenSource(executionCancellation.Token);
        var heartbeat = MaintainLeaseAsync(lease, executionCancellation, reason =>
        {
            Interlocked.CompareExchange(ref stopReason, (int)reason, 0);
        }, heartbeatCancellation.Token);
        IEnvironmentRuntimeSession? environmentSession = null;
        IDisposable? environmentScope = null;

        try
        {
            if (_environmentCoordinator is not null)
            {
                environmentSession = _environmentCoordinator.CreateRunSession(lease);
                environmentScope = ExecutionEnvironmentContext.Push(environmentSession);
            }

            var context = new AgentRunContext(
                lease,
                (checkpoint, cancellationToken) => _backend.SaveCheckpointAsync(
                    lease,
                    checkpoint,
                    cancellationToken));

            using var tenantScope = _tenantContextAccessor is not null
                && !string.IsNullOrWhiteSpace(lease.Request.ScopeKey)
                && !lease.Request.ScopeKey.Contains(':', StringComparison.Ordinal)
                ? _tenantContextAccessor.BeginScope(new AgentTenantContext(lease.Request.ScopeKey))
                : null;

            var result = await handler.ExecuteAsync(context, executionCancellation.Token).ConfigureAwait(false);

            var reasonAfterRun = (RunWorkerStopReason)Volatile.Read(ref stopReason);
            if (reasonAfterRun == RunWorkerStopReason.LeaseLost)
                return;

            // W5/D3: a handler that already produced a result persists it, even once host shutdown has begun, using a
            // short grace period instead of the stopping token. Only a run whose handler never finished is left to
            // lease expiry.
            using var persistCancellation = new CancellationTokenSource(_options.ShutdownGracePeriod);
            var persistToken = persistCancellation.Token;

            // W4: execution cancelled by the run's deadline is a deadline failure, never a success.
            if (IsDeadlineElapsed(lease))
            {
                var failed = await _backend.FailAsync(
                    lease,
                    new AgentRunFailure("deadline_exceeded", "The run deadline elapsed during execution.", Retryable: false),
                    persistToken).ConfigureAwait(false);
                if (failed)
                {
                    await ApplyTerminalEnvironmentPolicyAsync(environmentSession, persistToken).ConfigureAwait(false);
                    await EmitCommittedOutcomeAsync(lease, runStarted, persistToken).ConfigureAwait(false);
                }
                return;
            }

            if (reasonAfterRun == RunWorkerStopReason.CancellationRequested)
            {
                // The backend turns an acknowledged cancellation into Cancelled for the run.
                var cancelled = await _backend.CompleteAsync(lease, cancellationToken: persistToken).ConfigureAwait(false);
                if (cancelled)
                {
                    await ApplyTerminalEnvironmentPolicyAsync(environmentSession, persistToken).ConfigureAwait(false);
                    await EmitCommittedOutcomeAsync(lease, runStarted, persistToken).ConfigureAwait(false);
                }
                return;
            }

            if (result is null)
                throw new InvalidOperationException("A run handler returned a null result.");

            switch (result.Disposition)
            {
                case AgentRunHandlerDisposition.Completed:
                    var completed = await _backend.CompleteAsync(lease, result.OutputJson, persistToken).ConfigureAwait(false);
                    if (completed)
                    {
                        await ApplyTerminalEnvironmentPolicyAsync(environmentSession, persistToken).ConfigureAwait(false);
                        await EmitCommittedOutcomeAsync(lease, runStarted, persistToken).ConfigureAwait(false);
                    }
                    break;
                case AgentRunHandlerDisposition.WaitingForInput:
                    if (result.CheckpointJson is null || string.IsNullOrWhiteSpace(result.PendingInputDescription))
                        throw new InvalidOperationException("A waiting result must include a checkpoint and input description.");
                    var waiting = await _backend.WaitForInputAsync(
                        lease,
                        result.CheckpointJson,
                        result.PendingInputDescription,
                        persistToken).ConfigureAwait(false);
                    if (waiting)
                    {
                        await ApplySuspendEnvironmentPolicyAsync(environmentSession, persistToken).ConfigureAwait(false);
                        await EmitCommittedOutcomeAsync(lease, runStarted, persistToken).ConfigureAwait(false);
                    }
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported run handler disposition '{result.Disposition}'.");
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping before the handler produced a result; leave the lease to expire so another worker
            // can recover and re-execute the run.
        }
        catch (OperationCanceledException)
        {
            var reason = (RunWorkerStopReason)Volatile.Read(ref stopReason);
            if (reason == RunWorkerStopReason.LeaseLost)
                return;

            if (reason == RunWorkerStopReason.CancellationRequested)
            {
                var completed = await _backend.CompleteAsync(lease, cancellationToken: CancellationToken.None).ConfigureAwait(false);
                if (completed)
                {
                    await ApplyTerminalEnvironmentPolicyAsync(environmentSession, CancellationToken.None).ConfigureAwait(false);
                    await EmitCommittedOutcomeAsync(lease, runStarted, CancellationToken.None).ConfigureAwait(false);
                }
                return;
            }

            if (IsDeadlineElapsed(lease))
            {
                // W4: the deadline cancelled execution, so record the outcome the deadline implies.
                var failed = await _backend.FailAsync(
                    lease,
                    new AgentRunFailure("deadline_exceeded", "The run deadline elapsed during execution.", Retryable: false),
                    CancellationToken.None).ConfigureAwait(false);
                if (failed)
                {
                    await ApplyTerminalEnvironmentPolicyAsync(environmentSession, CancellationToken.None).ConfigureAwait(false);
                    await EmitCommittedOutcomeAsync(lease, runStarted, CancellationToken.None).ConfigureAwait(false);
                }
                return;
            }

            // W3: a handler that cancels itself (an HttpClient timeout, for example) has not produced a permanent
            // failure; it goes through the retry policy like any other handler fault.
            LogRunHandlerFailed(
                _logger,
                lease.Request.HandlerId,
                lease.RunId,
                lease.Attempt,
                nameof(OperationCanceledException));

            var retried = await _backend.RetryAsync(
                lease,
                new AgentRunFailure("handler_cancelled", "The run handler cancelled its own execution.", Retryable: true),
                ComputeRetryDelay(lease.Attempt),
                CancellationToken.None).ConfigureAwait(false);
            if (retried)
                await EmitCommittedOutcomeAsync(lease, runStarted, CancellationToken.None).ConfigureAwait(false);
        }
        catch (EnvironmentCheckpointUnavailableException exception)
        {
            LogEnvironmentCheckpointUnavailable(_logger, exception.ProviderId);
            var failed = await _backend.FailAsync(
                lease,
                new AgentRunFailure(
                    EnvironmentFailureCodes.CheckpointUnavailable,
                    $"The execution environment checkpoint for provider '{exception.ProviderId}' is no longer available.",
                    Retryable: false),
                CancellationToken.None).ConfigureAwait(false);
            if (failed)
            {
                await ApplyTerminalEnvironmentPolicyAsync(environmentSession, CancellationToken.None).ConfigureAwait(false);
                await EmitCommittedOutcomeAsync(lease, runStarted, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            LogRunHandlerFailed(
                _logger,
                lease.Request.HandlerId,
                lease.RunId,
                lease.Attempt,
                exception.GetType().Name);

            var retryDelay = ComputeRetryDelay(lease.Attempt);
            var retried = await _backend.RetryAsync(
                lease,
                new AgentRunFailure("handler_failed", "The registered run handler failed; inspect worker diagnostics.", Retryable: true),
                retryDelay,
                CancellationToken.None).ConfigureAwait(false);
            if (retried)
                await EmitCommittedOutcomeAsync(lease, runStarted, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            deadlineTimer?.Dispose();
            environmentScope?.Dispose();
            environmentSession?.Dispose();
            heartbeatCancellation.Cancel();
            try
            {
                await heartbeat.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when the run ends or the worker is stopping.
            }
        }
    }

    private async Task EmitCommittedOutcomeAsync(AgentRunLease lease, long runStarted, CancellationToken cancellationToken)
    {
        var record = await _backend.GetAsync(lease.RunId, cancellationToken).ConfigureAwait(false);
        if (record is null)
            return;

        var handlerTag = new KeyValuePair<string, object?>("agent.handler_id", lease.Request.HandlerId);
        var elapsedMs = Stopwatch.GetElapsedTime(runStarted).TotalMilliseconds;
        switch (record.Status)
        {
            case AgentRunStatus.Succeeded:
                MyAgentsTelemetry.RunsCompleted.Add(1, handlerTag);
                MyAgentsTelemetry.RunDuration.Record(elapsedMs, handlerTag);
                break;
            case AgentRunStatus.WaitingForInput:
                MyAgentsTelemetry.RunsWaitingForInput.Add(1, handlerTag);
                MyAgentsTelemetry.RunDuration.Record(elapsedMs, handlerTag);
                break;
            case AgentRunStatus.RetryScheduled:
                MyAgentsTelemetry.RunsRetried.Add(1, handlerTag);
                MyAgentsTelemetry.RunDuration.Record(elapsedMs, handlerTag);
                break;
            case AgentRunStatus.Failed:
            case AgentRunStatus.DeadlineExceeded:
                MyAgentsTelemetry.RunsFailed.Add(1, handlerTag);
                MyAgentsTelemetry.RunDuration.Record(elapsedMs, handlerTag);
                break;
        }
    }

    private async Task ApplySuspendEnvironmentPolicyAsync(
        IEnvironmentRuntimeSession? session,
        CancellationToken cancellationToken)
    {
        if (session is null)
            return;

        try
        {
            await session.ApplySuspendPolicyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogEnvironmentLifecycleFailed(_logger, "suspend", exception.GetType().Name);
        }
    }

    private async Task ApplyTerminalEnvironmentPolicyAsync(
        IEnvironmentRuntimeSession? session,
        CancellationToken cancellationToken)
    {
        if (session is null)
            return;

        try
        {
            await session.ApplyTerminalPolicyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogEnvironmentLifecycleFailed(_logger, "terminal", exception.GetType().Name);
        }
    }

    private async Task MaintainLeaseAsync(
        AgentRunLease lease,
        CancellationTokenSource executionCancellation,
        Action<RunWorkerStopReason> setStopReason,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(_options.LeaseRenewalInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var renewal = await _backend.RenewLeaseAsync(
                    lease,
                    _options.LeaseDuration,
                    cancellationToken).ConfigureAwait(false);

                if (!renewal.LeaseIsValid)
                {
                    setStopReason(RunWorkerStopReason.LeaseLost);
                    executionCancellation.Cancel();
                    return;
                }

                if (renewal.CancellationRequested)
                {
                    setStopReason(RunWorkerStopReason.CancellationRequested);
                    executionCancellation.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected when the run finishes or the host begins shutdown.
        }
        catch (Exception exception)
        {
            setStopReason(RunWorkerStopReason.LeaseLost);
            executionCancellation.Cancel();
            LogLeaseRenewalFailed(_logger, lease.RunId, exception.GetType().Name);
        }
    }

    /// <summary>
    /// True when the run's deadline has elapsed. The worker cancels execution with a re-armable deadline timer, so a
    /// cancellation observed at or after the deadline belongs to the deadline, not to the handler.
    /// </summary>
    private bool IsDeadlineElapsed(AgentRunLease lease) =>
        lease.Request.Deadline is { } deadline && deadline <= _timeProvider.GetUtcNow();

    private TimeSpan ComputeRetryDelay(int attempt)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 30);
        var ticks = _options.BaseRetryDelay.Ticks;
        if (ticks == 0)
            return TimeSpan.Zero;

        var multiplier = 1L << exponent;
        var delayTicks = ticks > _options.MaximumRetryDelay.Ticks / multiplier
            ? _options.MaximumRetryDelay.Ticks
            : Math.Min(ticks * multiplier, _options.MaximumRetryDelay.Ticks);
        return TimeSpan.FromTicks(delayTicks);
    }

    private static void ValidateOptions(AgentRunWorkerOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxConcurrentRuns, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.IdlePollInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.LeaseDuration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.LeaseRenewalInterval, TimeSpan.Zero);
        if (options.LeaseRenewalInterval >= options.LeaseDuration)
            throw new ArgumentException("Lease renewal interval must be shorter than the lease duration.", nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.ShutdownGracePeriod, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BaseRetryDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaximumRetryDelay, options.BaseRetryDelay);
    }

    private enum RunWorkerStopReason
    {
        None,
        LeaseLost,
        CancellationRequested,
    }

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Error,
        Message = "Agent run worker loop failed with {ExceptionType}; polling will resume after the idle delay.")]
    private static partial void LogWorkerLoopFailed(ILogger logger, string exceptionType);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Error,
        Message = "Run handler {HandlerId} failed for run {RunId} attempt {Attempt} with {ExceptionType}.")]
    private static partial void LogRunHandlerFailed(
        ILogger logger,
        string handlerId,
        string runId,
        int attempt,
        string exceptionType);

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Warning,
        Message = "Lease renewal failed for run {RunId} with {ExceptionType}; the handler was cancelled.")]
    private static partial void LogLeaseRenewalFailed(ILogger logger, string runId, string exceptionType);

    [LoggerMessage(
        EventId = 4,
        Level = LogLevel.Warning,
        Message = "Waiting for a run notification failed with {ExceptionType}; falling back to polling.")]
    private static partial void LogNotificationWaitFailed(ILogger logger, string exceptionType);

    [LoggerMessage(
        EventId = 5,
        Level = LogLevel.Warning,
        Message = "Execution environment {Phase} lifecycle action failed with {ExceptionType}; the binding will be reconciled later.")]
    private static partial void LogEnvironmentLifecycleFailed(ILogger logger, string phase, string exceptionType);

    [LoggerMessage(
        EventId = 6,
        Level = LogLevel.Error,
        Message = "The referenced execution environment checkpoint for provider {ProviderId} is unavailable; failing the run permanently.")]
    private static partial void LogEnvironmentCheckpointUnavailable(ILogger logger, string providerId);

    [LoggerMessage(
        EventId = 7,
        Level = LogLevel.Error,
        Message = "The deadline timer for run {RunId} handler {HandlerId} failed to initialize with {ExceptionType}; the run will be retried.")]
    private static partial void LogDeadlineTimerFailed(
        ILogger logger,
        string handlerId,
        string runId,
        string exceptionType);
}
