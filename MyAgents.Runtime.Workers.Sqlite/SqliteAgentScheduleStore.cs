using System.Globalization;
using Microsoft.Data.Sqlite;
using MyAgents.Core.Execution;
using MyAgents.Sqlite.Internal;

namespace MyAgents.Runtime.Workers.Sqlite;

/// <summary>
/// SQLite-backed durable store for recurring UTC agent run schedules.
/// </summary>
public sealed class SqliteAgentScheduleStore : IAgentScheduleStore
{
    private readonly string _connectionString;
    private readonly TimeProvider _timeProvider;

    /// <summary>Opens or creates the SQLite schedule store at the supplied database path.</summary>
    public SqliteAgentScheduleStore(string databasePath, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 30,
        }.ToString();
        _timeProvider = timeProvider ?? TimeProvider.System;
        InitializeDatabase();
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

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);

        var existing = await GetCoreAsync(connection, transaction, definition.ScheduleId, cancellationToken).ConfigureAwait(false);
        if (existing is not null &&
            !string.Equals(existing.Definition.ScopeKey, definition.ScopeKey, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(
                $"Schedule '{definition.ScheduleId}' belongs to a different scope.");
        }

        var createdAtUtc = existing?.CreatedAtUtc ?? nowUtc;
        var status = existing?.Status ?? AgentScheduleStatus.Active;
        var lastTriggered = existing?.LastTriggeredAtUtc;

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO agent_schedules (
                schedule_id, cron_expression, handler_id, input_json, scope_key,
                max_attempts, missed_policy, status, next_run_at_utc, last_triggered_at_utc,
                created_at_utc, updated_at_utc)
            VALUES (
                $schedule_id, $cron_expression, $handler_id, $input_json, $scope_key,
                $max_attempts, $missed_policy, $status, $next_run_at_utc, $last_triggered_at_utc,
                $created_at_utc, $updated_at_utc)
            ON CONFLICT(schedule_id) DO UPDATE SET
                cron_expression = excluded.cron_expression,
                handler_id = excluded.handler_id,
                input_json = excluded.input_json,
                scope_key = excluded.scope_key,
                max_attempts = excluded.max_attempts,
                missed_policy = excluded.missed_policy,
                next_run_at_utc = excluded.next_run_at_utc,
                updated_at_utc = excluded.updated_at_utc;
            """;
        command.Parameters.AddWithValue("$schedule_id", definition.ScheduleId);
        command.Parameters.AddWithValue("$cron_expression", cron.Expression);
        command.Parameters.AddWithValue("$handler_id", definition.HandlerId);
        command.Parameters.AddWithValue("$input_json", definition.InputJson);
        command.Parameters.AddWithValue("$scope_key", (object?)definition.ScopeKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$max_attempts", definition.MaxAttempts);
        command.Parameters.AddWithValue("$missed_policy", (int)definition.MissedPolicy);
        command.Parameters.AddWithValue("$status", (int)status);
        command.Parameters.AddWithValue("$next_run_at_utc", FormatTimestamp(nextRunAtUtc));
        command.Parameters.AddWithValue("$last_triggered_at_utc", lastTriggered is null ? DBNull.Value : FormatTimestamp(lastTriggered.Value));
        command.Parameters.AddWithValue("$created_at_utc", FormatTimestamp(createdAtUtc));
        command.Parameters.AddWithValue("$updated_at_utc", FormatTimestamp(nowUtc));

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        transaction.Commit();

        var normalizedDef = definition with { CronExpression = cron.Expression };
        return new AgentScheduleRecord(normalizedDef, status, nextRunAtUtc, lastTriggered, createdAtUtc, nowUtc);
    }

    /// <inheritdoc />
    public async ValueTask<AgentScheduleRecord?> GetAsync(
        string scheduleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await GetCoreAsync(connection, transaction: null, scheduleId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentScheduleRecord>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM agent_schedules ORDER BY schedule_id ASC;";

        var results = new List<AgentScheduleRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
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

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE agent_schedules
            SET status = $paused, updated_at_utc = $updated_at_utc
            WHERE schedule_id = $schedule_id AND status = $active;
            """;
        command.Parameters.AddWithValue("$paused", (int)AgentScheduleStatus.Paused);
        command.Parameters.AddWithValue("$active", (int)AgentScheduleStatus.Active);
        command.Parameters.AddWithValue("$updated_at_utc", FormatTimestamp(nowUtc));
        command.Parameters.AddWithValue("$schedule_id", scheduleId);

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<bool> ResumeAsync(
        string scheduleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        var nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);

        var existing = await GetCoreAsync(connection, transaction, scheduleId, cancellationToken).ConfigureAwait(false);
        if (existing is null || existing.Status != AgentScheduleStatus.Paused)
        {
            transaction.Commit();
            return false;
        }

        var nextRunAtUtc = CronSchedule.Parse(existing.Definition.CronExpression).GetNextOccurrenceUtc(nowUtc);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            UPDATE agent_schedules
            SET status = $active, next_run_at_utc = $next_run_at_utc, updated_at_utc = $updated_at_utc
            WHERE schedule_id = $schedule_id AND status = $paused;
            """;
        command.Parameters.AddWithValue("$active", (int)AgentScheduleStatus.Active);
        command.Parameters.AddWithValue("$paused", (int)AgentScheduleStatus.Paused);
        command.Parameters.AddWithValue("$next_run_at_utc", FormatTimestamp(nextRunAtUtc));
        command.Parameters.AddWithValue("$updated_at_utc", FormatTimestamp(nowUtc));
        command.Parameters.AddWithValue("$schedule_id", scheduleId);

        var updated = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        transaction.Commit();
        return updated;
    }

    /// <inheritdoc />
    public async ValueTask<bool> RemoveAsync(
        string scheduleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM agent_schedules WHERE schedule_id = $schedule_id;";
        command.Parameters.AddWithValue("$schedule_id", scheduleId);

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentScheduleRecord>> ListDueAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT * FROM agent_schedules
            WHERE status = $active AND next_run_at_utc <= $now_utc
            ORDER BY next_run_at_utc ASC, schedule_id ASC;
            """;
        command.Parameters.AddWithValue("$active", (int)AgentScheduleStatus.Active);
        command.Parameters.AddWithValue("$now_utc", FormatTimestamp(nowUtc));

        var results = new List<AgentScheduleRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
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

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE agent_schedules
            SET next_run_at_utc = $new_next,
                last_triggered_at_utc = $last_triggered,
                updated_at_utc = $updated_at_utc
            WHERE schedule_id = $schedule_id
              AND status = $active
              AND next_run_at_utc = $expected_next;
            """;
        command.Parameters.AddWithValue("$new_next", FormatTimestamp(newNextRunAtUtc));
        command.Parameters.AddWithValue(
            "$last_triggered",
            lastTriggeredAtUtc == DateTimeOffset.MinValue
                ? (object)DBNull.Value
                : FormatTimestamp(lastTriggeredAtUtc));
        command.Parameters.AddWithValue("$updated_at_utc", FormatTimestamp(nowUtc));
        command.Parameters.AddWithValue("$schedule_id", scheduleId);
        command.Parameters.AddWithValue("$active", (int)AgentScheduleStatus.Active);
        command.Parameters.AddWithValue("$expected_next", FormatTimestamp(expectedNextRunAtUtc));

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <summary>The component name this store owns in the <c>myagents_schema</c> table.</summary>
    internal const string SchemaComponent = "schedules";

    private void InitializeDatabase()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA busy_timeout = 30000;
                """;
            pragma.ExecuteNonQuery();
        }

        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            SqliteSchemaVersion.Ensure(
                connection,
                transaction,
                SchemaComponent,
                currentVersion: 1,
                minimumCompatibleVersion: 1,
                "agent_schedules",
                ApplySchemaStep);
            transaction.Commit();
        }
    }

    private static void ApplySchemaStep(SqliteConnection connection, SqliteTransaction transaction, int version)
    {
        if (version != 1)
            throw new ArgumentOutOfRangeException(nameof(version), version, "Unknown schedule schema version.");

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS agent_schedules (
                schedule_id TEXT PRIMARY KEY NOT NULL,
                cron_expression TEXT NOT NULL,
                handler_id TEXT NOT NULL,
                input_json TEXT NOT NULL,
                scope_key TEXT NULL,
                max_attempts INTEGER NOT NULL,
                missed_policy INTEGER NOT NULL,
                status INTEGER NOT NULL,
                next_run_at_utc TEXT NOT NULL,
                last_triggered_at_utc TEXT NULL,
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_agent_schedules_due
                ON agent_schedules (status, next_run_at_utc);
            """;
        command.ExecuteNonQuery();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 30000;";
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task<AgentScheduleRecord?> GetCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string scheduleId,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT * FROM agent_schedules WHERE schedule_id = $schedule_id;";
        command.Parameters.AddWithValue("$schedule_id", scheduleId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadRecord(reader)
            : null;
    }

    private static AgentScheduleRecord ReadRecord(SqliteDataReader reader)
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
            NextRunAtUtc: ParseTimestamp(reader.GetString(8)),
            LastTriggeredAtUtc: reader.IsDBNull(9) ? null : ParseTimestamp(reader.GetString(9)),
            CreatedAtUtc: ParseTimestamp(reader.GetString(10)),
            UpdatedAtUtc: ParseTimestamp(reader.GetString(11)));
    }

    private static string FormatTimestamp(DateTimeOffset value)
        => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTimestamp(string value)
        => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
