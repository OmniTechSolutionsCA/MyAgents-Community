using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MyAgents.Core.Environments;
using MyAgents.Sqlite.Internal;

namespace MyAgents.Runtime.Workers.Sqlite;

/// <summary>
/// SQLite-backed durable execution environment binding store (RFC 0019 §5.3). Owns its table
/// <c>agent_run_environments</c> and its own <c>environments</c> schema version row.
/// </summary>
public sealed class SqliteExecutionEnvironmentStore : IExecutionEnvironmentStore
{
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web);

    internal const string SchemaComponent = "environments";
    internal const int CurrentSchemaVersion = 1;
    internal const int MinimumCompatibleSchemaVersion = 1;
    private const string TableName = "agent_run_environments";

    private readonly string _connectionString;
    private readonly TimeProvider _timeProvider;

    /// <summary>Opens or creates the environment binding store at the supplied database file path.</summary>
    public SqliteExecutionEnvironmentStore(string databasePath, TimeProvider? timeProvider = null)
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
    public async ValueTask<ExecutionEnvironmentBinding?> GetAsync(
        string bindingKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingKey);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT binding_key, scope_key, provider_id, client_key, handle, status, checkpoints_json,
                   fencing_token, version, retained_until_ticks
            FROM {TableName}
            WHERE binding_key = $binding_key
            """;
        command.Parameters.AddWithValue("$binding_key", bindingKey);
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
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        if (binding.Version == 0)
        {
            command.CommandText = $"""
                INSERT INTO {TableName} (
                    binding_key, scope_key, provider_id, client_key, handle, status, checkpoints_json,
                    fencing_token, version, retained_until_ticks, created_ticks)
                VALUES ($binding_key, $scope_key, $provider_id, $client_key, $handle, $status, $checkpoints_json,
                    $fencing_token, 1, $retained_until_ticks, $created_ticks)
                ON CONFLICT(binding_key) DO NOTHING
                """;
            command.Parameters.AddWithValue("$created_ticks", _timeProvider.GetUtcNow().UtcTicks);
        }
        else
        {
            command.CommandText = $"""
                UPDATE {TableName} SET
                    scope_key = $scope_key,
                    provider_id = $provider_id,
                    client_key = $client_key,
                    handle = $handle,
                    status = $status,
                    checkpoints_json = $checkpoints_json,
                    fencing_token = $fencing_token,
                    version = version + 1,
                    retained_until_ticks = $retained_until_ticks
                WHERE binding_key = $binding_key
                    AND version = $version
                    AND fencing_token <= $fencing_token
                """;
            command.Parameters.AddWithValue("$version", binding.Version);
        }

        AddSaveParameters(command, binding, checkpointsJson);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryDeleteAsync(
        string bindingKey,
        long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingKey);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            DELETE FROM {TableName}
            WHERE binding_key = $binding_key AND version = $version
            """;
        command.Parameters.AddWithValue("$binding_key", bindingKey);
        command.Parameters.AddWithValue("$version", expectedVersion);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ExecutionEnvironmentBinding> ListOpenAsync(
        int limit,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
            yield break;

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT binding_key, scope_key, provider_id, client_key, handle, status, checkpoints_json,
                   fencing_token, version, retained_until_ticks
            FROM {TableName}
            WHERE status != {(int)EnvironmentBindingStatus.Released}
            ORDER BY created_ticks, binding_key
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return ReadBinding(reader);
        }
    }

    private void InitializeDatabase()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                """;
            pragma.ExecuteNonQuery();
        }

        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            SqliteSchemaVersion.Ensure(
                connection,
                transaction,
                SchemaComponent,
                CurrentSchemaVersion,
                MinimumCompatibleSchemaVersion,
                TableName,
                ApplySchemaStep);
            transaction.Commit();
        }
    }

    private static void ApplySchemaStep(SqliteConnection connection, SqliteTransaction transaction, int version)
    {
        if (version != 1)
            throw new ArgumentOutOfRangeException(nameof(version), version, "Unknown environment schema version.");

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {TableName} (
                binding_key TEXT PRIMARY KEY,
                scope_key TEXT NULL,
                provider_id TEXT NOT NULL,
                client_key TEXT NOT NULL,
                handle TEXT NULL,
                status INTEGER NOT NULL,
                checkpoints_json TEXT NOT NULL,
                fencing_token INTEGER NOT NULL,
                version INTEGER NOT NULL,
                retained_until_ticks INTEGER NULL,
                created_ticks INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_agent_run_environments_open
                ON {TableName}(status, created_ticks, binding_key);
            """;
        command.ExecuteNonQuery();
    }

    private async ValueTask<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA synchronous = NORMAL";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static void AddSaveParameters(
        SqliteCommand command,
        ExecutionEnvironmentBinding binding,
        string checkpointsJson)
    {
        command.Parameters.AddWithValue("$binding_key", binding.BindingKey);
        command.Parameters.AddWithValue("$scope_key", (object?)binding.ScopeKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$provider_id", binding.ProviderId);
        command.Parameters.AddWithValue("$client_key", binding.ClientKey);
        command.Parameters.AddWithValue("$handle", (object?)binding.Handle ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", (int)binding.Status);
        command.Parameters.AddWithValue("$checkpoints_json", checkpointsJson);
        command.Parameters.AddWithValue("$fencing_token", binding.FencingToken);
        command.Parameters.AddWithValue("$retained_until_ticks",
            binding.RetainedUntil is { } retained ? retained.UtcTicks : DBNull.Value);
    }

    private static ExecutionEnvironmentBinding ReadBinding(SqliteDataReader reader)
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
            RetainedUntil = reader.IsDBNull(9)
                ? null
                : new DateTimeOffset(reader.GetInt64(9), TimeSpan.Zero),
        };
    }
}
