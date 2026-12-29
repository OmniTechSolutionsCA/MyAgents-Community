namespace MyAgents.Core.Execution;

/// <summary>
/// Durable persistence boundary for recurring UTC agent run schedules.
/// </summary>
public interface IAgentScheduleStore
{
    /// <summary>Creates a new schedule or updates an existing one by <see cref="AgentScheduleDefinition.ScheduleId"/>.</summary>
    ValueTask<AgentScheduleRecord> UpsertAsync(
        AgentScheduleDefinition definition,
        CancellationToken cancellationToken = default);

    /// <summary>Gets a schedule by identifier, or <see langword="null"/> if not found.</summary>
    ValueTask<AgentScheduleRecord?> GetAsync(
        string scheduleId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists all configured schedules.</summary>
    ValueTask<IReadOnlyList<AgentScheduleRecord>> ListAsync(
        CancellationToken cancellationToken = default);

    /// <summary>Pauses an active schedule so it will not fire until resumed.</summary>
    ValueTask<bool> PauseAsync(
        string scheduleId,
        CancellationToken cancellationToken = default);

    /// <summary>Resumes a paused schedule and recomputes its next future UTC occurrence.</summary>
    ValueTask<bool> ResumeAsync(
        string scheduleId,
        CancellationToken cancellationToken = default);

    /// <summary>Removes a schedule permanently.</summary>
    ValueTask<bool> RemoveAsync(
        string scheduleId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists active schedules whose <see cref="AgentScheduleRecord.NextRunAtUtc"/> is at or before <paramref name="nowUtc"/>.</summary>
    ValueTask<IReadOnlyList<AgentScheduleRecord>> ListDueAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically advances a schedule's watermark only when its persisted <see cref="AgentScheduleRecord.NextRunAtUtc"/>
    /// still equals <paramref name="expectedNextRunAtUtc"/>.
    /// </summary>
    /// <param name="lastTriggeredAtUtc">
    /// The last triggered occurrence, or <see cref="DateTimeOffset.MinValue"/> when no occurrence has fired.
    /// </param>
    ValueTask<bool> TryAdvanceAsync(
        string scheduleId,
        DateTimeOffset expectedNextRunAtUtc,
        DateTimeOffset newNextRunAtUtc,
        DateTimeOffset lastTriggeredAtUtc,
        CancellationToken cancellationToken = default);
}
