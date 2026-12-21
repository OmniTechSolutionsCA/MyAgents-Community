using System.Text.Json;
using MyAgents.Core.Environments;
using MyAgents.Postgres.Internal;
using Npgsql;
using NpgsqlTypes;

namespace MyAgents.Runtime.Workers.Postgres;

/// <summary>
/// PostgreSQL-backed durable execution environment binding store (RFC 0019 §5.3). Owns its table
/// <c>agent_run_environments</c> and its own <c>environments</c> schema version row.
/// </summary>
public sealed class PostgresExecutionEnvironmentStore : IExecutionEnvironmentStore, IAsyncDisposable
{
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web);

    internal const string SchemaComponent = "environments";
    internal const int CurrentSchemaVersion = 1;
    internal const int MinimumCompatibleSchemaVersion = 1;
    private const string TableName = "agent_run_environments";

    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates a store from a PostgreSQL connection string.</summary>
    public PostgresExecutionEnvironmentStore(string connectionString, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _ownsDataSource = true;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Creates a store over an existing data source.</summary>
    public PostgresExecutionEnvironmentStore(NpgsqlDataSource dataSource, TimeProvider? timeProvider = null)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _ownsDataSource = false;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Ensures the environment binding table exists at <see cref="CurrentSchemaVersion"/>.</summary>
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
                    TableName,
                    SchemaStep,
                    token).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ExecutionEnvironmentBinding?> GetAsync(
        string bindingKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingKey);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            SELECT binding_key, scope_key, provider_id, client_key, handle, status, checkpoints_json,
                   fencing_token, version, retained_until_at
            FROM {TableName}
            WHERE binding_key = $1
            """, connection);
        command.Parameters.AddWithValue(bindingKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadBinding(reader) : null;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TrySaveAsync(
        ExecutionEnvironmentBinding binding,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentException.ThrowIfNullOrWhiteSpace(binding.BindingKey);
        if (binding.Checkpoints is null)
            throw new ArgumentException("The binding checkpoint list is required.", nameof(binding));

        var checkpointsJson = JsonSerializer.Serialize(binding.Checkpoints, s_jsonOptions);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        if (binding.Version == 0)
        {
            command.CommandText = $"""
                INSERT INTO {TableName} (
                    binding_key, scope_key, provider_id, client_key, handle, status, checkpoints_json,
                    fencing_token, version, retained_until_at, created_at)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, 1, $9, $10)
                ON CONFLICT (binding_key) DO NOTHING
                """;
            command.Parameters.AddWithValue(binding.BindingKey);
            command.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)binding.ScopeKey ?? DBNull.Value);
            command.Parameters.AddWithValue(binding.ProviderId);
            command.Parameters.AddWithValue(binding.ClientKey);
            command.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)binding.Handle ?? DBNull.Value);
            command.Parameters.AddWithValue((int)binding.Status);
            command.Parameters.AddWithValue(checkpointsJson);
            command.Parameters.AddWithValue(binding.FencingToken);
            AddNullableTimestamp(command, NpgsqlDbType.TimestampTz, binding.RetainedUntil);
            AddNullableTimestamp(command, NpgsqlDbType.TimestampTz, _timeProvider.GetUtcNow());
        }
        else
        {
            command.CommandText = $"""
                UPDATE {TableName} SET
                    scope_key = $2,
                    provider_id = $3,
                    client_key = $4,
                    handle = $5,
                    status = $6,
                    checkpoints_json = $7,
                    fencing_token = $8,
                    version = version + 1,
                    retained_until_at = $9
                WHERE binding_key = $1
                    AND version = $10
                    AND fencing_token <= $8
                """;
            command.Parameters.AddWithValue(binding.BindingKey);
            command.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)binding.ScopeKey ?? DBNull.Value);
            command.Parameters.AddWithValue(binding.ProviderId);
            command.Parameters.AddWithValue(binding.ClientKey);
            command.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)binding.Handle ?? DBNull.Value);
            command.Parameters.AddWithValue((int)binding.Status);
            command.Parameters.AddWithValue(checkpointsJson);
            command.Parameters.AddWithValue(binding.FencingToken);
            AddNullableTimestamp(command, NpgsqlDbType.TimestampTz, binding.RetainedUntil);
            command.Parameters.AddWithValue(binding.Version);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryDeleteAsync(
        string bindingKey,
        long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingKey);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            DELETE FROM {TableName}
            WHERE binding_key = $1 AND version = $2
            """, connection);
        command.Parameters.AddWithValue(bindingKey);
        command.Parameters.AddWithValue(expectedVersion);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ExecutionEnvironmentBinding> ListOpenAsync(
        int limit,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
            yield break;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            SELECT binding_key, scope_key, provider_id, client_key, handle, status, checkpoints_json,
                   fencing_token, version, retained_until_at
            FROM {TableName}
            WHERE status != {(int)EnvironmentBindingStatus.Released}
            ORDER BY created_at, binding_key
            LIMIT $1
            """, connection);
        command.Parameters.AddWithValue(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return ReadBinding(reader);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_ownsDataSource)
            await _dataSource.DisposeAsync().ConfigureAwait(false);
    }

    private static string SchemaStep(int version) => version switch
    {
        1 => $"""
            CREATE TABLE IF NOT EXISTS {TableName} (
                binding_key TEXT PRIMARY KEY,
                scope_key TEXT NULL,
                provider_id TEXT NOT NULL,
                client_key TEXT NOT NULL,
                handle TEXT NULL,
                status INTEGER NOT NULL,
                checkpoints_json TEXT NOT NULL,
                fencing_token BIGINT NOT NULL,
                version BIGINT NOT NULL,
                retained_until_at TIMESTAMPTZ NULL,
                created_at TIMESTAMPTZ NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_agent_run_environments_open
                ON {TableName}(status, created_at, binding_key);
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(version), version, "Unknown environment schema version."),
    };

    private static void AddNullableTimestamp(NpgsqlCommand command, NpgsqlDbType type, DateTimeOffset? value)
    {
        var parameter = command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = type });
        parameter.Value = value is { } timestamp ? timestamp.ToUniversalTime() : DBNull.Value;
    }

    private static ExecutionEnvironmentBinding ReadBinding(NpgsqlDataReader reader)
    {
        var checkpointsJson = reader.GetString(6);
        var checkpoints = JsonSerializer.Deserialize<EnvironmentCheckpointRef[]>(checkpointsJson, s_jsonOptions)
            ?? Array.Empty<EnvironmentCheckpointRef>();
        return new ExecutionEnvironmentBinding(
            BindingKey: reader.GetString(0),
            ScopeKey: reader.IsDBNull(1) ? null : reader.GetString(1),
            ProviderId: reader.GetString(2),
            ClientKey: reader.GetString(3),
            Handle: reader.IsDBNull(4) ? null : reader.GetString(4),
            Status: (EnvironmentBindingStatus)reader.GetInt32(5),
            Checkpoints: checkpoints,
            FencingToken: reader.GetInt64(7),
            Version: reader.GetInt64(8))
        {
            RetainedUntil = reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
        };
    }
}
