using MyAgents.Core.Execution;
using MyAgents.Postgres.Internal;
using Npgsql;

namespace MyAgents.Runtime.Workers.Postgres;

/// <summary>
/// PostgreSQL-backed distributed <see cref="IModelRateLimiter"/> that enforces a shared
/// requests-per-minute (RPM) cap across horizontally scaled worker nodes.
/// </summary>
public sealed class PostgresModelRateLimiter : IModelRateLimiter, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;
    private readonly int _requestsPerMinute;

    /// <summary>Creates a distributed rate limiter from a PostgreSQL connection string.</summary>
    public PostgresModelRateLimiter(string connectionString, int requestsPerMinute = 120)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestsPerMinute);
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _ownsDataSource = true;
        _requestsPerMinute = requestsPerMinute;
    }

    /// <summary>Creates a distributed rate limiter from an existing <see cref="NpgsqlDataSource"/>.</summary>
    public PostgresModelRateLimiter(NpgsqlDataSource dataSource, int requestsPerMinute = 120)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestsPerMinute);
        _ownsDataSource = false;
        _requestsPerMinute = requestsPerMinute;
    }

    /// <summary>Ensures the <c>model_rate_limit_hits</c> table exists.</summary>
    internal const string SchemaComponent = "rate_limit";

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
                    "model_rate_limit_hits",
                    static version => version == 1
                        ? """
            CREATE TABLE IF NOT EXISTS model_rate_limit_hits (
                id BIGSERIAL PRIMARY KEY,
                model_id TEXT NOT NULL,
                acquired_at TIMESTAMPTZ NOT NULL DEFAULT now()
            );
            CREATE INDEX IF NOT EXISTS ix_model_rate_limit_hits_lookup
                ON model_rate_limit_hits(model_id, acquired_at);
            """
                        : throw new ArgumentOutOfRangeException(nameof(version), version, "Unknown rate_limit schema version."),
                    token).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IAsyncDisposable> AcquireAsync(
        string modelId,
        int estimatedTokens = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        while (true)
        {
            await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            // Serialize per-model window checks across all worker nodes.
            await using (var lockCmd = conn.CreateCommand())
            {
                lockCmd.Transaction = tx;
                lockCmd.CommandText = "SELECT pg_advisory_xact_lock(hashtext($1));";
                lockCmd.Parameters.AddWithValue(modelId);
                await lockCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var pruneCmd = conn.CreateCommand())
            {
                pruneCmd.Transaction = tx;
                pruneCmd.CommandText = "DELETE FROM model_rate_limit_hits WHERE model_id = $1 AND acquired_at <= now() - interval '1 minute';";
                pruneCmd.Parameters.AddWithValue(modelId);
                await pruneCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            long count;
            await using (var countCmd = conn.CreateCommand())
            {
                countCmd.Transaction = tx;
                countCmd.CommandText = "SELECT COUNT(*) FROM model_rate_limit_hits WHERE model_id = $1;";
                countCmd.Parameters.AddWithValue(modelId);
                count = (long)(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            }

            if (count < _requestsPerMinute)
            {
                await using var insertCmd = conn.CreateCommand();
                insertCmd.Transaction = tx;
                insertCmd.CommandText = "INSERT INTO model_rate_limit_hits (model_id, acquired_at) VALUES ($1, now());";
                insertCmd.Parameters.AddWithValue(modelId);
                await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return NoopAsyncDisposable.Instance;
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
        => _ownsDataSource ? _dataSource.DisposeAsync() : ValueTask.CompletedTask;

    private sealed class NoopAsyncDisposable : IAsyncDisposable
    {
        public static readonly NoopAsyncDisposable Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
