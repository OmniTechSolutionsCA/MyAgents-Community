using MyAgents.Core.Execution;
using MyAgents.Postgres.Internal;
using Npgsql;

namespace MyAgents.Runtime.Workers.Postgres;

/// <summary>
/// PostgreSQL-backed durable <see cref="IAgentScheduleStore"/> supporting multi-node horizontal
/// scaling with atomic compare-and-swap watermark advancement.
/// </summary>
public sealed class PostgresAgentScheduleStore : IAgentScheduleStore, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates a PostgreSQL schedule store from a connection string.</summary>
    public PostgresAgentScheduleStore(
        string connectionString,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _ownsDataSource = true;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Creates a PostgreSQL schedule store from an existing <see cref="NpgsqlDataSource"/>.</summary>
    public PostgresAgentScheduleStore(
        NpgsqlDataSource dataSource,
        TimeProvider? timeProvider = null)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _ownsDataSource = false;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Ensures the <c>agent_schedules</c> table and due-lookup index exist.</summary>
    internal const string SchemaComponent = "schedules";

    /// <summary>The schema version this build writes.</summary>
    internal const int CurrentSchemaVersion = 1;

    /// <summary>The oldest database version this build can read.</summary>
    internal const int MinimumCompatibleSchemaVersion = 1;

    /// <inheritdoc />
    public async ValueTask EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        await PostgresSchemaLock.ExecuteAsync(
            _dataSource,
            async (connection, transaction, token) =>
            {
                await PostgresSchemaVersion.EnsureAsync(
                    connection,
                    transaction,
                    SchemaComponent,
                    CurrentSchemaVersion,
                    MinimumCompatibleSchemaVersion,
                    "agent_schedules",
                    static version => version == 1
                        ? """
            CREATE TABLE IF NOT EXISTS agent_schedules (
                schedule_id TEXT PRIMARY KEY,
                cron_expression TEXT NOT NULL,
                handler_id TEXT NOT NULL,
                input_json TEXT NOT NULL,
                scope_key TEXT NULL,
                max_attempts INTEGER NOT NULL,
                missed_policy INTEGER NOT NULL,
                status INTEGER NOT NULL,
                next_run_at_utc TIMESTAMPTZ NOT NULL,
                last_triggered_at_utc TIMESTAMPTZ NULL,
                created_at_utc TIMESTAMPTZ NOT NULL,
                updated_at_utc TIMESTAMPTZ NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_agent_schedules_due
                ON agent_schedules (next_run_at_utc, schedule_id)
                WHERE status = 0;
            """
                        : throw new ArgumentOutOfRangeException(nameof(version), version, "Unknown schedules schema version."),
                    token).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<AgentScheduleRecord> UpsertAsync(
        AgentScheduleDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.ScheduleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.HandlerId);
        ArgumentNullException.ThrowIfNull(definition.InputJson);
        if (definition.MaxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(definition), "MaxAttempts must be at least 1.");

        var cron = CronSchedule.Parse(definition.CronExpression);
        var nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
        var nextRunAtUtc = cron.GetNextOccurrenceUtc(nowUtc);

        for (var attempt = 0; ; attempt++)
        {
            await using var cmd = _dataSource.CreateCommand("""
                INSERT INTO agent_schedules (
                    schedule_id, cron_expression, handler_id, input_json, scope_key,
                    max_attempts, missed_policy, status, next_run_at_utc, last_triggered_at_utc,
                    created_at_utc, updated_at_utc)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, NULL, $10, $10)
                ON CONFLICT (schedule_id) DO UPDATE SET
                    cron_expression = EXCLUDED.cron_expression,
                    handler_id = EXCLUDED.handler_id,
                    input_json = EXCLUDED.input_json,
                    scope_key = EXCLUDED.scope_key,
                    max_attempts = EXCLUDED.max_attempts,
                    missed_policy = EXCLUDED.missed_policy,
                    next_run_at_utc = EXCLUDED.next_run_at_utc,
                    updated_at_utc = EXCLUDED.updated_at_utc
                WHERE agent_schedules.scope_key IS NOT DISTINCT FROM EXCLUDED.scope_key
                RETURNING schedule_id, cron_expression, handler_id, input_json, scope_key,
                          max_attempts, missed_policy, status, next_run_at_utc, last_triggered_at_utc,
                          created_at_utc, updated_at_utc;
                """);
            cmd.Parameters.AddWithValue(definition.ScheduleId);
            cmd.Parameters.AddWithValue(cron.Expression);
            cmd.Parameters.AddWithValue(definition.HandlerId);
            cmd.Parameters.AddWithValue(definition.InputJson);
            cmd.Parameters.AddWithValue((object?)definition.ScopeKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue(definition.MaxAttempts);
            cmd.Parameters.AddWithValue((int)definition.MissedPolicy);
            cmd.Parameters.AddWithValue((int)AgentScheduleStatus.Active);
            cmd.Parameters.AddWithValue(nextRunAtUtc);
            cmd.Parameters.AddWithValue(nowUtc);

            AgentScheduleRecord? updated = null;
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    updated = ReadRecord(reader);
            }

            if (updated is not null)
                return updated;

            var existing = await GetAsync(definition.ScheduleId, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                throw new UnauthorizedAccessException(
                    $"Schedule '{definition.ScheduleId}' belongs to a different scope.");
            }

            if (attempt >= 2)
            {
                throw new InvalidOperationException(
                    $"Schedule '{definition.ScheduleId}' changed concurrently during upsert.");
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<AgentScheduleRecord?> GetAsync(
        string scheduleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);

        await using var cmd = _dataSource.CreateCommand("""
            SELECT schedule_id, cron_expression, handler_id, input_json, scope_key,
                   max_attempts, missed_policy, status, next_run_at_utc, last_triggered_at_utc,
                   created_at_utc, updated_at_utc
            FROM agent_schedules
            WHERE schedule_id = $1;
            """);
        cmd.Parameters.AddWithValue(scheduleId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadRecord(reader)
            : null;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentScheduleRecord>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        await using var cmd = _dataSource.CreateCommand("""
            SELECT schedule_id, cron_expression, handler_id, input_json, scope_key,
                   max_attempts, missed_policy, status, next_run_at_utc, last_triggered_at_utc,
                   created_at_utc, updated_at_utc
            FROM agent_schedules
            ORDER BY schedule_id ASC;
            """);

        var results = new List<AgentScheduleRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadRecord(reader));
        }

        return results;
    }

    /// <inheritdoc />
    public async ValueTask<bool> PauseAsync(
        string scheduleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        var nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();

        await using var cmd = _dataSource.CreateCommand("""
            UPDATE agent_schedules
            SET status = $1, updated_at_utc = $2
            WHERE schedule_id = $3 AND status = $4;
            """);
        cmd.Parameters.AddWithValue((int)AgentScheduleStatus.Paused);
        cmd.Parameters.AddWithValue(nowUtc);
        cmd.Parameters.AddWithValue(scheduleId);
        cmd.Parameters.AddWithValue((int)AgentScheduleStatus.Active);

        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<bool> ResumeAsync(
        string scheduleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        var nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        string? cronExpression = null;
        await using (var selectCmd = new NpgsqlCommand(
            "SELECT cron_expression FROM agent_schedules WHERE schedule_id = $1 AND status = $2 FOR UPDATE;",
            connection,
            transaction))
        {
            selectCmd.Parameters.AddWithValue(scheduleId);
            selectCmd.Parameters.AddWithValue((int)AgentScheduleStatus.Paused);
            var scalar = await selectCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            cronExpression = scalar as string;
        }

        if (cronExpression is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        var nextRunAtUtc = CronSchedule.Parse(cronExpression).GetNextOccurrenceUtc(nowUtc);
        await using var updateCmd = new NpgsqlCommand("""
            UPDATE agent_schedules
            SET status = $1, next_run_at_utc = $2, updated_at_utc = $3
            WHERE schedule_id = $4 AND status = $5;
            """, connection, transaction);
        updateCmd.Parameters.AddWithValue((int)AgentScheduleStatus.Active);
        updateCmd.Parameters.AddWithValue(nextRunAtUtc);
        updateCmd.Parameters.AddWithValue(nowUtc);
        updateCmd.Parameters.AddWithValue(scheduleId);
        updateCmd.Parameters.AddWithValue((int)AgentScheduleStatus.Paused);

        var updated = await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }

    /// <inheritdoc />
    public async ValueTask<bool> RemoveAsync(
        string scheduleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);

        await using var cmd = _dataSource.CreateCommand("DELETE FROM agent_schedules WHERE schedule_id = $1;");
        cmd.Parameters.AddWithValue(scheduleId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentScheduleRecord>> ListDueAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = _dataSource.CreateCommand("""
            SELECT schedule_id, cron_expression, handler_id, input_json, scope_key,
                   max_attempts, missed_policy, status, next_run_at_utc, last_triggered_at_utc,
                   created_at_utc, updated_at_utc
            FROM agent_schedules
            WHERE status = $1 AND next_run_at_utc <= $2
            ORDER BY next_run_at_utc ASC, schedule_id ASC;
            """);
        cmd.Parameters.AddWithValue((int)AgentScheduleStatus.Active);
        cmd.Parameters.AddWithValue(nowUtc.ToUniversalTime());

        var results = new List<AgentScheduleRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadRecord(reader));
        }

        return results;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryAdvanceAsync(
        string scheduleId,
        DateTimeOffset expectedNextRunAtUtc,
        DateTimeOffset newNextRunAtUtc,
        DateTimeOffset lastTriggeredAtUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        var nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();

        await using var cmd = _dataSource.CreateCommand("""
            UPDATE agent_schedules
            SET next_run_at_utc = $1,
                last_triggered_at_utc = $2,
                updated_at_utc = $3
            WHERE schedule_id = $4
              AND status = $5
              AND next_run_at_utc = $6;
            """);
        cmd.Parameters.AddWithValue(newNextRunAtUtc.ToUniversalTime());
        cmd.Parameters.AddWithValue(
            lastTriggeredAtUtc == DateTimeOffset.MinValue
                ? (object)DBNull.Value
                : lastTriggeredAtUtc.ToUniversalTime());
        cmd.Parameters.AddWithValue(nowUtc);
        cmd.Parameters.AddWithValue(scheduleId);
        cmd.Parameters.AddWithValue((int)AgentScheduleStatus.Active);
        cmd.Parameters.AddWithValue(expectedNextRunAtUtc.ToUniversalTime());

        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
        => _ownsDataSource ? _dataSource.DisposeAsync() : ValueTask.CompletedTask;

    private static AgentScheduleRecord ReadRecord(NpgsqlDataReader reader)
    {
        var definition = new AgentScheduleDefinition(
            ScheduleId: reader.GetString(0),
            CronExpression: reader.GetString(1),
            HandlerId: reader.GetString(2),
            InputJson: reader.GetString(3),
            ScopeKey: reader.IsDBNull(4) ? null : reader.GetString(4),
            MaxAttempts: reader.GetInt32(5),
            MissedPolicy: (MissedOccurrencePolicy)reader.GetInt32(6));

        return new AgentScheduleRecord(
            Definition: definition,
            Status: (AgentScheduleStatus)reader.GetInt32(7),
            NextRunAtUtc: reader.GetFieldValue<DateTimeOffset>(8).ToUniversalTime(),
            LastTriggeredAtUtc: reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9).ToUniversalTime(),
            CreatedAtUtc: reader.GetFieldValue<DateTimeOffset>(10).ToUniversalTime(),
            UpdatedAtUtc: reader.GetFieldValue<DateTimeOffset>(11).ToUniversalTime());
    }
}
