using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyAgents.Core;
using MyAgents.Core.Execution;

namespace MyAgents.Runtime.Workers;

/// <summary>
/// Generic Host background service that evaluates due <see cref="IAgentScheduleStore"/> records
/// and submits at most one durable <see cref="AgentRunRequest"/> per scheduled UTC occurrence.
/// </summary>
public sealed class AgentRunSchedulerService : BackgroundService
{
    private static readonly Action<ILogger, Exception?> s_logTickFailed =
        LoggerMessage.Define(LogLevel.Error, new EventId(1, nameof(AgentRunSchedulerService)), "Durable schedule tick failed.");

    private readonly IAgentScheduleStore _scheduleStore;
    private readonly IAgentRunBackend _runBackend;
    private readonly AgentRunSchedulerOptions _options;
    private readonly ILogger<AgentRunSchedulerService> _logger;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates a durable run scheduler service.</summary>
    public AgentRunSchedulerService(
        IAgentScheduleStore scheduleStore,
        IAgentRunBackend runBackend,
        IOptions<AgentRunSchedulerOptions> options,
        ILogger<AgentRunSchedulerService> logger,
        TimeProvider? timeProvider = null)
    {
        _scheduleStore = scheduleStore ?? throw new ArgumentNullException(nameof(scheduleStore));
        _runBackend = runBackend ?? throw new ArgumentNullException(nameof(runBackend));
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value ?? throw new ArgumentException("Scheduler options are required.", nameof(options));
        _options.Validate();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Evaluates all currently due schedules once and submits runs according to each schedule's
    /// <see cref="MissedOccurrencePolicy"/>. Returns the number of newly submitted (non-deduplicated) runs.
    /// </summary>
    public async ValueTask<int> TickAsync(CancellationToken cancellationToken = default)
    {
        MyAgentsTelemetry.ScheduleTicks.Add(1);
        var nowUtc = _timeProvider.GetUtcNow();
        var dueSchedules = await _scheduleStore.ListDueAsync(nowUtc, cancellationToken).ConfigureAwait(false);
        var submittedCount = 0;

        foreach (var record in dueSchedules)
        {
            submittedCount += await ProcessScheduleAsync(record, nowUtc, cancellationToken).ConfigureAwait(false);
        }

        return submittedCount;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                s_logTickFailed(_logger, ex);
            }

            try
            {
                await Task.Delay(_options.PollInterval, _timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async ValueTask<int> ProcessScheduleAsync(
        AgentScheduleRecord record,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var def = record.Definition;
        var cron = CronSchedule.Parse(def.CronExpression);
        var occurrencesToFire = new List<DateTimeOffset>();
        DateTimeOffset nextFutureRun;

        switch (def.MissedPolicy)
        {
            case MissedOccurrencePolicy.Skip:
            {
                if (nowUtc - record.NextRunAtUtc <= _options.GraceWindow)
                {
                    occurrencesToFire.Add(record.NextRunAtUtc);
                }

                nextFutureRun = cron.GetNextOccurrenceUtc(nowUtc);
                break;
            }
            case MissedOccurrencePolicy.CatchUpOne:
            {
                var latestMissed = record.NextRunAtUtc;
                var probe = cron.GetNextOccurrenceUtc(latestMissed);
                while (probe <= nowUtc)
                {
                    latestMissed = probe;
                    probe = cron.GetNextOccurrenceUtc(latestMissed);
                }

                occurrencesToFire.Add(latestMissed);
                nextFutureRun = probe;
                break;
            }
            case MissedOccurrencePolicy.CatchUpAll:
            {
                var cursor = record.NextRunAtUtc;
                while (cursor <= nowUtc && occurrencesToFire.Count < _options.MaxCatchUpOccurrences)
                {
                    occurrencesToFire.Add(cursor);
                    cursor = cron.GetNextOccurrenceUtc(cursor);
                }

                nextFutureRun = cursor;
                break;
            }
            default:
                throw new InvalidOperationException($"Unsupported missed-occurrence policy '{def.MissedPolicy}'.");
        }

        var submittedCount = 0;
        DateTimeOffset lastTriggered = record.LastTriggeredAtUtc ?? DateTimeOffset.MinValue;

        foreach (var occurrenceUtc in occurrencesToFire)
        {
            var idempotencyKey = CreateOccurrenceIdempotencyKey(def.ScheduleId, occurrenceUtc);
            var request = new AgentRunRequest(
                HandlerId: def.HandlerId,
                InputJson: def.InputJson,
                IdempotencyKey: idempotencyKey,
                ScopeKey: def.ScopeKey,
                MaxAttempts: def.MaxAttempts);

            var submission = await _runBackend.SubmitAsync(request, cancellationToken).ConfigureAwait(false);
            var scheduleTag = new KeyValuePair<string, object?>("agent.schedule_id", def.ScheduleId);
            if (!submission.WasDeduplicated)
            {
                submittedCount++;
                MyAgentsTelemetry.ScheduleRunsSubmitted.Add(1, scheduleTag);
            }
            else
            {
                MyAgentsTelemetry.ScheduleRunsDeduplicated.Add(1, scheduleTag);
            }

            lastTriggered = occurrenceUtc;
        }

        await _scheduleStore.TryAdvanceAsync(
            def.ScheduleId,
            expectedNextRunAtUtc: record.NextRunAtUtc,
            newNextRunAtUtc: nextFutureRun,
            lastTriggeredAtUtc: lastTriggered,
            cancellationToken).ConfigureAwait(false);

        return submittedCount;
    }

    /// <summary>Creates the deterministic idempotency key for a scheduled UTC occurrence.</summary>
    public static string CreateOccurrenceIdempotencyKey(string scheduleId, DateTimeOffset occurrenceUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        var utc = occurrenceUtc.ToUniversalTime();
        return $"schedule:{scheduleId}:{utc.ToString("yyyyMMdd'T'HHmm'Z'", CultureInfo.InvariantCulture)}";
    }
}
