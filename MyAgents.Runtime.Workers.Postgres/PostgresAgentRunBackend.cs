using System.Diagnostics;
using System.Text.Json.Serialization.Metadata;
using System.Text.Json;
using System.Text;
using MyAgents.Core.Execution;
using MyAgents.Postgres.Internal;
using Npgsql;

namespace MyAgents.Runtime.Workers.Postgres;

/// <summary>
/// PostgreSQL-backed durable <see cref="IAgentRunBackend"/> supporting multi-node horizontal
/// scaling via <c>FOR UPDATE SKIP LOCKED</c> work claiming and atomic fencing tokens.
/// </summary>
/// <remarks>
/// RFC 0011 §6.2: every mutation runs in one transaction that locks the run row, applies the shared lifecycle
/// transition, and writes the column projection and the JSON record together. Status values are always bound from
/// <see cref="AgentRunStatus"/>, never written as literals, so the SQL cannot drift from the enum again.
/// </remarks>
public sealed class PostgresAgentRunBackend :
    IAgentRunBackend,
    IAgentRunControlPlane,
    IAgentRunBatchCatalog,
    IAgentRunBatchController,
    IAgentRunNotificationSource,
    IAsyncDisposable
{
    /// <summary>How many full runs a single claim may skip before giving up (all candidates at their scope limit).</summary>
    private const int MaxClaimCandidatesPerCall = 20;

    /// <summary>How many of the oldest claimable runs one fairness comparison considers.</summary>
    private const int ClaimCandidateWindow = 32;

    /// <summary>
    /// How many times a claim re-selects after losing its chosen run to a concurrent claimer. It must cover the whole
    /// fairness window: every candidate can be taken by another claimer, and giving up before the window is exhausted
    /// turns a busy queue into a worker that reports "nothing to do" while runs are waiting.
    /// </summary>
    private const int ClaimLockAttempts = ClaimCandidateWindow;

    /// <summary>Rows one expiry pass may touch before continuing in a follow-up pass.</summary>
    private const int ExpiryBatchSize = 200;

    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;
    private readonly TimeProvider _timeProvider;
    private readonly JsonTypeInfo<AgentRunRecord> _recordTypeInfo;
    private readonly AgentRunBackendOptions _options;

    /// <summary>Serializes waits on the single long-lived LISTEN connection (P17).</summary>
    private readonly SemaphoreSlim _listenerGate = new(1, 1);

    private NpgsqlConnection? _listenerConnection;

    /// <summary>Creates a PostgreSQL run backend from a connection string.</summary>
    public PostgresAgentRunBackend(
        string connectionString,
        JsonTypeInfo<AgentRunRecord> recordTypeInfo,
        TimeProvider? timeProvider = null,
        AgentRunBackendOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _ownsDataSource = true;
        _recordTypeInfo = recordTypeInfo ?? throw new ArgumentNullException(nameof(recordTypeInfo));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _options = options ?? new AgentRunBackendOptions();
        _options.Validate();
    }

    /// <summary>Creates a PostgreSQL run backend from an existing <see cref="NpgsqlDataSource"/>.</summary>
    public PostgresAgentRunBackend(
        NpgsqlDataSource dataSource,
        JsonTypeInfo<AgentRunRecord> recordTypeInfo,
        TimeProvider? timeProvider = null,
        AgentRunBackendOptions? options = null)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _ownsDataSource = false;
        _recordTypeInfo = recordTypeInfo ?? throw new ArgumentNullException(nameof(recordTypeInfo));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _options = options ?? new AgentRunBackendOptions();
        _options.Validate();
    }

    /// <summary>
    /// Deduplication lookup. It matches the <c>ux_agent_runs_scope_idempotency</c> expression index, so idempotency
    /// keys are unique per scope (a null scope is its own scope), as <see cref="AgentRunRequest.IdempotencyKey"/>
    /// documents. It returns the stored record so the request can be compared (<see cref="AgentRunIdempotency"/>);
    /// only submissions that reuse a key pay for that read.
    /// </summary>
    internal const string FindByIdempotencyKeySql =
        "SELECT record_json::text FROM agent_runs WHERE COALESCE(scope_key, '') = COALESCE($1::text, '') AND idempotency_key = $2 LIMIT 1;";

    /// <summary>
    /// Ensures the <c>agent_runs</c> table and indexes exist. Databases created before 1.7.0 had a global
    /// <c>UNIQUE (idempotency_key)</c> index; it is replaced by the per-scope <c>ux_agent_runs_scope_idempotency</c>.
    /// Existing rows always satisfy the per-scope index, so the upgrade cannot fail on data.
    /// </summary>
    /// <summary>The component name this backend owns in the <c>myagents_schema</c> table.</summary>
    internal const string SchemaComponent = "runs";

    /// <summary>The schema version this build writes. Version 2 adds the indexes 2.0 relies on.</summary>
    internal const int CurrentSchemaVersion = 2;

    /// <summary>The oldest database version this build can read: 1.6.0 and later.</summary>
    internal const int MinimumCompatibleSchemaVersion = 1;

    /// <summary>
    /// Ensures the <c>agent_runs</c> table and indexes exist at <see cref="CurrentSchemaVersion"/>. Databases created
    /// before 1.7.0 had a global <c>UNIQUE (idempotency_key)</c> index; version 2 replaces it with the per-scope
    /// <c>ux_agent_runs_scope_idempotency</c>. Existing rows always satisfy the per-scope index.
    /// </summary>
    /// <exception cref="SchemaVersionMismatchException">
    /// The database is newer than this build, or older than it can read. The node refuses to start rather than run
    /// against a schema it would corrupt.
    /// </exception>
    public async ValueTask EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        // R2: one version row per component, migrated under the shared advisory lock, refusing anything newer or older
        // than this build can read. Steps are transactional, so a crash mid-upgrade leaves the previous version.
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
                    "agent_runs",
                    RunSchemaStep,
                    token).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The DDL for one schema version. Version 1 is the 1.6.0 shape; later versions are additive deltas.</summary>
    private static string RunSchemaStep(int version) => version switch
    {
        1 => """
            CREATE TABLE IF NOT EXISTS agent_runs (
                run_id TEXT PRIMARY KEY,
                scope_key TEXT NULL,
                idempotency_key TEXT NULL,
                batch_id TEXT NULL,
                case_id TEXT NULL,
                status INTEGER NOT NULL,
                created_at TIMESTAMPTZ NOT NULL,
                deadline_at TIMESTAMPTZ NULL,
                next_attempt_at TIMESTAMPTZ NULL,
                lease_expires_at TIMESTAMPTZ NULL,
                fencing_token BIGINT NOT NULL DEFAULT 0,
                record_json JSONB NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_agent_runs_claimable
                ON agent_runs(status, next_attempt_at, lease_expires_at, created_at)
                WHERE status IN (0, 1);
            CREATE UNIQUE INDEX IF NOT EXISTS ix_agent_runs_idempotency
                ON agent_runs(idempotency_key)
                WHERE idempotency_key IS NOT NULL;
            """,
        // 2.0: per-scope idempotency, a waiting-deadline index that covers waiting runs, retry/lease/batch/listing
        // indexes, and the removal of the global idempotency index.
        2 => """
            CREATE INDEX IF NOT EXISTS ix_agent_runs_retry
                ON agent_runs(next_attempt_at)
                WHERE status = 3;
            DROP INDEX IF EXISTS ix_agent_runs_waiting_deadline;
            CREATE INDEX IF NOT EXISTS ix_agent_runs_waiting_deadline
                ON agent_runs(deadline_at)
                WHERE status = 2 AND deadline_at IS NOT NULL;
            CREATE INDEX IF NOT EXISTS ix_agent_runs_leased_edge
                ON agent_runs(lease_expires_at)
                WHERE status = 1;
            CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_runs_scope_idempotency
                ON agent_runs((COALESCE(scope_key, '')), idempotency_key)
                WHERE idempotency_key IS NOT NULL;
            DROP INDEX IF EXISTS ix_agent_runs_idempotency;
            CREATE INDEX IF NOT EXISTS ix_agent_runs_scope_created
                ON agent_runs(scope_key, created_at, run_id);
            CREATE INDEX IF NOT EXISTS ix_agent_runs_created
                ON agent_runs(created_at, run_id);
            CREATE INDEX IF NOT EXISTS ix_agent_runs_batch_created
                ON agent_runs(batch_id, created_at, run_id);
            CREATE INDEX IF NOT EXISTS ix_agent_runs_leased_scope
                ON agent_runs(scope_key)
                WHERE status = 1;
            -- The claim window is read in created_at order; without this the LIMIT still sorts the whole backlog.
            CREATE INDEX IF NOT EXISTS ix_agent_runs_dispatch_ready
                ON agent_runs(created_at, run_id)
                WHERE status = 0 AND next_attempt_at IS NULL;
            -- Promoted retries are claimable at next_attempt_at, so that column orders their dispatch scan.
            CREATE INDEX IF NOT EXISTS ix_agent_runs_dispatch_due
                ON agent_runs(next_attempt_at, run_id)
                WHERE status = 0 AND next_attempt_at IS NOT NULL;
            -- The idle maintenance probe asks "is any queued run past its deadline"; without this it scans the backlog.
            CREATE INDEX IF NOT EXISTS ix_agent_runs_queued_deadline
                ON agent_runs(deadline_at)
                WHERE status = 0 AND deadline_at IS NOT NULL;
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(version), version, "Unknown run schema version."),
    };

    /// <inheritdoc />
    public async ValueTask<AgentRunSubmission> SubmitAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var effectiveOutstandingLimit = request.ScopeKey is not null
            ? await _options.ResolveMaxOutstandingRunsAsync(request.ScopeKey, cancellationToken).ConfigureAwait(false)
            : _options.MaxOutstandingRunsPerScope;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Idempotency is checked before admission, as IAgentRunBackend documents.
        if (request.IdempotencyKey is not null)
        {
            if (await FindByIdempotencyKeyAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false)
                is { } duplicate)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return AgentRunIdempotency.Deduplicate(duplicate.RunId, duplicate.Request, request);
            }
        }

        if (effectiveOutstandingLimit is { } outstandingLimit)
        {
            // P7: the count and the insert must be atomic per scope, so submissions race one at a time.
            await LockScopeAsync(connection, transaction, request.ScopeKey ?? string.Empty, cancellationToken)
                .ConfigureAwait(false);
            var outstanding = await CountOutstandingAsync(connection, transaction, request.ScopeKey, cancellationToken)
                .ConfigureAwait(false);
            if (outstanding >= outstandingLimit)
                throw new AgentRunAdmissionRejectedException(request.ScopeKey, outstandingLimit);
        }

        // timestamptz stores microseconds; keep the record's CreatedAt identical to the column so the keyset cursor a
        // caller passes back compares exactly with what the database ordered by.
        var now = TruncateToMicroseconds(_timeProvider.GetUtcNow());
        var runId = Guid.NewGuid().ToString("N");
        var record = new AgentRunRecord(
            runId,
            request,
            AgentRunStatus.Queued,
            Attempt: 0,
            FailureCount: 0,
            CreatedAt: now,
            UpdatedAt: now);

        await using var insert = new NpgsqlCommand("""
            INSERT INTO agent_runs (
                run_id, scope_key, idempotency_key, batch_id, case_id,
                status, created_at, deadline_at, next_attempt_at, fencing_token, record_json
            )
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, 0, $10::jsonb)
            ON CONFLICT ((COALESCE(scope_key, '')), idempotency_key) WHERE idempotency_key IS NOT NULL DO NOTHING
            RETURNING run_id;
            """, connection, transaction);
        insert.Parameters.AddWithValue(runId);
        insert.Parameters.AddWithValue((object?)request.ScopeKey ?? DBNull.Value);
        insert.Parameters.AddWithValue((object?)request.IdempotencyKey ?? DBNull.Value);
        insert.Parameters.AddWithValue((object?)request.BatchId ?? DBNull.Value);
        insert.Parameters.AddWithValue((object?)request.CaseId ?? DBNull.Value);
        insert.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Queued });
        insert.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        insert.Parameters.Add(TimestampParameter(request.Deadline));
        insert.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        insert.Parameters.AddWithValue(JsonSerializer.Serialize(record, _recordTypeInfo));

        var inserted = await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (inserted is string existingOrNewId)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            await NotifyRunAvailableAsync(existingOrNewId, cancellationToken).ConfigureAwait(false);
            return new AgentRunSubmission(existingOrNewId, WasDeduplicated: false);
        }

        // The key already exists in this scope (possibly inserted by a concurrent submit): same request deduplicates,
        // a different request is a conflict.
        var existing = await FindByIdempotencyKeyAsync(connection, transaction, request, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("The idempotency key conflicted, but no run holds it in this scope.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AgentRunIdempotency.Deduplicate(existing.RunId, existing.Request, request);
    }

    private async ValueTask<AgentRunRecord?> FindByIdempotencyKeyAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        AgentRunRequest request,
        CancellationToken cancellationToken)
    {
        await using var lookup = new NpgsqlCommand(FindByIdempotencyKeySql, connection, transaction);
        lookup.Parameters.AddWithValue((object?)request.ScopeKey ?? DBNull.Value);
        lookup.Parameters.AddWithValue(request.IdempotencyKey!);
        return await lookup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string json
            ? JsonSerializer.Deserialize(json, _recordTypeInfo)
            : null;
    }

    /// <inheritdoc />
    public async ValueTask<AgentRunRecord?> GetAsync(string runId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        await using var cmd = _dataSource.CreateCommand("SELECT record_json::text FROM agent_runs WHERE run_id = $1;");
        cmd.Parameters.AddWithValue(runId);

        var json = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return json is null ? null : JsonSerializer.Deserialize(json, _recordTypeInfo);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentRunRecord>> ListRunsAsync(
        AgentRunQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();

        await using var cmd = _dataSource.CreateCommand();
        ConfigureListRunsCommand(cmd, query);

        var records = new List<AgentRunRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var record = JsonSerializer.Deserialize(reader.GetString(0), _recordTypeInfo);
            if (record is not null)
                records.Add(record);
        }

        return records;
    }

    /// <summary>Builds the keyset listing statement for <paramref name="query"/> (exposed for query-plan tests).</summary>
    internal static void ConfigureListRunsCommand(NpgsqlCommand cmd, AgentRunQuery query)
    {
        // Only supplied filters become predicates, so the planner can seek ix_agent_runs_scope_created (or
        // ix_agent_runs_created) and read rows already in ORDER BY order instead of scanning and sorting.
        var sql = new StringBuilder("SELECT record_json::text FROM agent_runs WHERE TRUE");
        if (query.ScopeKey is not null)
            sql.Append(" AND scope_key = ").Append(Bind(cmd, query.ScopeKey));
        if (query.Status is { } status)
            sql.Append(" AND status = ").Append(Bind(cmd, (int)status));
        if (query.HandlerId is not null)
        {
            var handler = Bind(cmd, query.HandlerId);
            sql.Append(" AND (record_json->'Request'->>'HandlerId' = ").Append(handler)
                .Append(" OR record_json->'request'->>'handlerId' = ").Append(handler).Append(')');
        }

        if (query.CreatedBefore is { } createdBefore)
        {
            var at = Bind(cmd, createdBefore.ToUniversalTime());
            if (query.CreatedBeforeRunId is not null)
                sql.Append(" AND (created_at, run_id) < (").Append(at).Append(", ").Append(Bind(cmd, query.CreatedBeforeRunId)).Append(')');
            else
                sql.Append(" AND created_at < ").Append(at);
        }

        sql.Append(" ORDER BY created_at DESC, run_id DESC LIMIT ").Append(Bind(cmd, query.Limit)).Append(';');
        cmd.CommandText = sql.ToString();

        static string Bind<T>(NpgsqlCommand command, T value)
        {
            command.Parameters.Add(new NpgsqlParameter<T> { TypedValue = value });
            return "$" + command.Parameters.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static DateTimeOffset TruncateToMicroseconds(DateTimeOffset value) =>
        value.AddTicks(-(value.UtcTicks % TimeSpan.TicksPerMicrosecond));

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentScopeQueueDepth>> GetQueueDepthsAsync(
        string? scopeKey = null,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = _dataSource.CreateCommand("""
            SELECT
                scope_key,
                COUNT(*) FILTER (WHERE status IN ($2, $3))::int AS queued_count,
                COUNT(*) FILTER (WHERE status = $4)::int AS leased_count,
                COUNT(*) FILTER (WHERE status = $5)::int AS waiting_count,
                COUNT(*) FILTER (WHERE status IN ($6, $7))::int AS failed_count
            FROM agent_runs
            WHERE scope_key IS NOT NULL
              AND ($1::text IS NULL OR scope_key = $1)
            GROUP BY scope_key
            ORDER BY scope_key;
            """);
        cmd.Parameters.AddWithValue((object?)scopeKey ?? DBNull.Value);
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Queued });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.RetryScheduled });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Leased });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.WaitingForInput });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Failed });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.DeadlineExceeded });

        var results = new List<AgentScopeQueueDepth>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new AgentScopeQueueDepth(
                reader.GetString(0),
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.GetInt32(3),
                reader.GetInt32(4)));
        }

        return results;
    }

    /// <inheritdoc />
    public async ValueTask<AgentRunSubmission?> ReplayAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var record = await GetAsync(runId, cancellationToken).ConfigureAwait(false);
        if (record is null || !AgentRunReplay.IsReplayable(record.Status))
            return null;

        return await SubmitAsync(AgentRunReplay.CreateRequest(record, _timeProvider.GetUtcNow()), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<AgentRunReplayBatchResult> ReplayBatchAsync(
        AgentRunQuery filter,
        CancellationToken cancellationToken = default) =>
        AgentRunReplay.ReplayBatchAsync(this, this, filter, _timeProvider.GetUtcNow, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentRunRecord>> GetBatchRunsAsync(
        string batchId,
        CancellationToken cancellationToken = default)
        => GetBatchRunsAsync(batchId, scopeKey: null, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentRunRecord>> GetBatchRunsAsync(
        string batchId,
        string? scopeKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);

        await using var cmd = _dataSource.CreateCommand("""
            SELECT record_json::text FROM agent_runs
            WHERE batch_id = $1
              AND ($2::text IS NULL OR COALESCE(scope_key, '') = $2::text)
            ORDER BY created_at ASC, run_id ASC;
            """);
        cmd.Parameters.AddWithValue(batchId);
        cmd.Parameters.AddWithValue((object?)scopeKey ?? DBNull.Value);

        var results = new List<AgentRunRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var record = JsonSerializer.Deserialize(reader.GetString(0), _recordTypeInfo);
            if (record is not null) results.Add(record);
        }
        return results;
    }

    /// <inheritdoc />
    public ValueTask<int> CancelBatchAsync(string batchId, CancellationToken cancellationToken = default)
        => CancelBatchAsync(batchId, scopeKey: null, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<int> CancelBatchAsync(
        string batchId,
        string? scopeKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);

        var now = TruncateToMicroseconds(_timeProvider.GetUtcNow());
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using var select = new NpgsqlCommand("""
            SELECT run_id, record_json::text FROM agent_runs
            WHERE batch_id = $1
              AND status NOT IN ($2, $3, $4, $5)
              AND ($6::text IS NULL OR COALESCE(scope_key, '') = $6::text)
            FOR UPDATE;
            """, connection, transaction);
        select.Parameters.AddWithValue(batchId);
        select.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Succeeded });
        select.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Failed });
        select.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Cancelled });
        select.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.DeadlineExceeded });
        select.Parameters.AddWithValue((object?)scopeKey ?? DBNull.Value);

        var affected = new List<(string RunId, string Json)>();
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                affected.Add((reader.GetString(0), reader.GetString(1)));
        }

        foreach (var (runId, json) in affected)
        {
            var record = JsonSerializer.Deserialize(json, _recordTypeInfo)
                ?? throw new InvalidOperationException($"Run '{runId}' could not be deserialized.");
            var updated = record.Status == AgentRunStatus.Leased
                ? record with { CancellationRequested = true, UpdatedAt = now }
                : SetTerminal(record, AgentRunStatus.Cancelled, failureMessage: null, now);
            await WriteAsync(connection, transaction, updated, fencingToken: null, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return affected.Count;
    }

    /// <summary>
    /// Waits for a PostgreSQL <c>NOTIFY myagents_runs_available</c> signal up to <paramref name="timeout"/>,
    /// returning <see langword="true"/> if a notification arrived or <see langword="false"/> on timeout.
    /// </summary>
    /// <remarks>
    /// P17: the <c>LISTEN</c> is established once and kept open. Listening per call leaves a gap in which a
    /// notification is delivered to nobody, and the caller then waits out the whole timeout.
    /// </remarks>
    /// <summary>Explicit implementation of the optional worker capability (RFC 0013 J2).</summary>
    ValueTask<bool> IAgentRunNotificationSource.WaitForRunAvailableAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken)
        => WaitForNotificationAsync(timeout, cancellationToken);

    public async ValueTask<bool> WaitForNotificationAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        await _listenerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var listener = await EnsureListeningAsync(cancellationToken).ConfigureAwait(false);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);

            try
            {
                await listener.WaitAsync(cts.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }
        finally
        {
            _listenerGate.Release();
        }
    }

    private async ValueTask<NpgsqlConnection> EnsureListeningAsync(CancellationToken cancellationToken)
    {
        if (_listenerConnection is { State: System.Data.ConnectionState.Open })
            return _listenerConnection;

        if (_listenerConnection is not null)
        {
            await _listenerConnection.DisposeAsync().ConfigureAwait(false);
            _listenerConnection = null;
        }

        var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var listenCmd = new NpgsqlCommand("LISTEN myagents_runs_available;", connection);
            await listenCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _listenerConnection = connection;
        return connection;
    }

    private async ValueTask NotifyRunAvailableAsync(string runId, CancellationToken cancellationToken)
    {
        await using var notifyCmd = _dataSource.CreateCommand("SELECT pg_notify('myagents_runs_available', $1);");
        notifyCmd.Parameters.AddWithValue(runId);
        await notifyCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<AgentRunLease?> ClaimAsync(
        string workerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
        => ClaimAsync(workerId, leaseDuration, filter: null, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<AgentRunLease?> ClaimAsync(
        string workerId,
        TimeSpan leaseDuration,
        AgentRunClaimFilter? filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

        var now = TruncateToMicroseconds(_timeProvider.GetUtcNow());
        var leaseExpiresAt = now.Add(leaseDuration);
        var leaseId = Guid.NewGuid().ToString("N");
        var handlerFilter = filter?.HandlerIds is { Count: > 0 } ids ? ids.ToArray() : null;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Expiry and retry promotion are maintenance, not part of every claim: an expired lease is not claimable
        // directly (see the candidate query), so correctness only needs maintenance to run before the run can be
        // claimed again, which is within one interval or immediately when the queue looks empty.
        var maintenanceDue = IsMaintenanceDue();
        if (maintenanceDue)
            await RunMaintenanceAsync(connection, transaction, now, cancellationToken).ConfigureAwait(false);

        var skipped = new List<string>();
        for (var attempt = 0; attempt < MaxClaimCandidatesPerCall; attempt++)
        {
            var candidate = await FindClaimCandidateAsync(
                connection, transaction, now, filter, handlerFilter, skipped, cancellationToken).ConfigureAwait(false);
            if (candidate is null)
            {
                // Nothing claimable. Before reporting idle, run the maintenance passes only when one of them has work
                // (one indexed probe), so a poll on an idle queue stays a couple of statements instead of a scan.
                if (!maintenanceDue && skipped.Count == 0 &&
                    await HasMaintenanceWorkAsync(connection, transaction, now, cancellationToken).ConfigureAwait(false))
                {
                    await RunMaintenanceAsync(connection, transaction, now, cancellationToken).ConfigureAwait(false);
                    candidate = await FindClaimCandidateAsync(
                        connection, transaction, now, filter, handlerFilter, skipped, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (candidate is null)
                    break;
            }

            var (record, currentFencingToken) = candidate.Value;

            // B2/P6: resolve the scope's leased limit (per-tenant override or the global default) and count only
            // after serializing claimers of that scope, so concurrent nodes cannot both pass the check.
            var scopeLimit = record.Request.ScopeKey is { } scope
                ? await _options.ResolveMaxLeasedRunsAsync(scope, cancellationToken).ConfigureAwait(false)
                    ?? _options.MaxLeasedRunsPerScope
                : _options.MaxLeasedRunsPerScope;

            if (scopeLimit is { } limit)
            {
                await LockScopeAsync(
                    connection, transaction, record.Request.ScopeKey ?? string.Empty, cancellationToken)
                    .ConfigureAwait(false);
                var leased = await CountLeasedAsync(
                    connection, transaction, record.Request.ScopeKey, now, cancellationToken).ConfigureAwait(false);
                if (leased >= limit)
                {
                    skipped.Add(record.RunId);
                    continue;
                }
            }

            var nextToken = Math.Max(currentFencingToken + 1, (record.FencingToken ?? 0) + 1);
            var claimed = record with
            {
                Status = AgentRunStatus.Leased,
                Attempt = record.Attempt + 1,
                UpdatedAt = now,
                WorkerId = workerId,
                LeaseId = leaseId,
                FencingToken = nextToken,
                LeaseExpiresAt = leaseExpiresAt,
                CancellationRequested = false,
            };

            await WriteAsync(connection, transaction, claimed, nextToken, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return ToLease(claimed, nextToken);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <inheritdoc />
    public async ValueTask<AgentRunLeaseRenewal> RenewLeaseAsync(
        AgentRunLease lease,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

        var now = TruncateToMicroseconds(_timeProvider.GetUtcNow());
        var expiresAt = now.Add(leaseDuration);
        var renewed = await MutateAsync(lease.RunId, record =>
        {
            if (!IsCurrentLease(record, lease, now))
                return null;

            // P4/P12: renewal is the only channel that tells a worker to stop, and it updates the stored lease too.
            return record with { LeaseExpiresAt = expiresAt, UpdatedAt = now };
        }, cancellationToken).ConfigureAwait(false);

        return renewed is null
            ? new AgentRunLeaseRenewal(LeaseIsValid: false, CancellationRequested: false)
            : new AgentRunLeaseRenewal(LeaseIsValid: true, renewed.CancellationRequested, expiresAt);
    }

    /// <inheritdoc />
    public async ValueTask<bool> SaveCheckpointAsync(
        AgentRunLease lease,
        string checkpointJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(checkpointJson);

        // Checkpoints are written every tool round, so this stays one fenced statement rather than a locked
        // read-modify-write: the conditions are the ones IsCurrentLease/SaveCheckpoint enforce, expressed in SQL.
        var now = TruncateToMicroseconds(_timeProvider.GetUtcNow());
        await using var cmd = _dataSource.CreateCommand("""
            UPDATE agent_runs
            SET record_json = jsonb_set(record_json, '{checkpointJson}', to_jsonb($1::text))
            WHERE run_id = $2
              AND fencing_token = $3
              AND status = $4
              AND lease_expires_at > $5
              AND COALESCE((record_json->>'cancellationRequested')::boolean, false) = false
              AND (deadline_at IS NULL OR deadline_at > $5);
            """);
        cmd.Parameters.AddWithValue(checkpointJson);
        cmd.Parameters.AddWithValue(lease.RunId);
        cmd.Parameters.AddWithValue(lease.FencingToken);
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Leased });
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });

        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<bool> CompleteAsync(
        AgentRunLease lease,
        string? outputJson = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);

        var now = TruncateToMicroseconds(_timeProvider.GetUtcNow());
        var updated = await MutateAsync(lease.RunId, record =>
        {
            if (!IsCurrentLease(record, lease, now))
                return null;

            if (record.CancellationRequested)
                return SetTerminal(record, AgentRunStatus.Cancelled, failureMessage: null, now);
            if (IsPastDeadline(record, now))
                return SetTerminal(record, AgentRunStatus.DeadlineExceeded,
                    "The run deadline elapsed during execution.", now);

            return SetTerminal(record with { OutputJson = outputJson, FailureCode = null }, AgentRunStatus.Succeeded, null, now);
        }, cancellationToken).ConfigureAwait(false);

        return updated is not null;
    }

    /// <inheritdoc />
    public async ValueTask<bool> WaitForInputAsync(
        AgentRunLease lease,
        string checkpointJson,
        string pendingInputDescription,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(checkpointJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(pendingInputDescription);

        var now = TruncateToMicroseconds(_timeProvider.GetUtcNow());
        var updated = await MutateAsync(lease.RunId, record =>
        {
            if (!IsCurrentLease(record, lease, now))
                return null;

            if (record.CancellationRequested)
                return SetTerminal(record, AgentRunStatus.Cancelled, failureMessage: null, now);
            if (IsPastDeadline(record, now))
                return SetTerminal(record, AgentRunStatus.DeadlineExceeded,
                    "The run deadline elapsed during execution.", now);

            return record with
            {
                Status = AgentRunStatus.WaitingForInput,
                CheckpointJson = checkpointJson,
                ResumeInputJson = null,
                PendingInputDescription = pendingInputDescription,
                UpdatedAt = now,
                WorkerId = null,
                LeaseId = null,
                LeaseExpiresAt = null,
                FencingToken = null,
                CancellationRequested = false,
            };
        }, cancellationToken).ConfigureAwait(false);

        return updated is not null;
    }

    /// <inheritdoc />
    public async ValueTask<bool> ResumeAsync(
        string runId,
        string? resumeInputJson = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        var now = TruncateToMicroseconds(_timeProvider.GetUtcNow());
        var updated = await MutateAsync(runId, record =>
        {
            // P1: a waiting run is WaitingForInput, not RetryScheduled.
            if (record.Status != AgentRunStatus.WaitingForInput)
                return null;

            if (IsPastDeadline(record, now))
                return SetTerminal(record, AgentRunStatus.DeadlineExceeded,
                    "The run deadline elapsed while waiting for input.", now);

            return record with
            {
                Status = AgentRunStatus.Queued,
                ResumeInputJson = resumeInputJson,
                PendingInputDescription = null,
                UpdatedAt = now,
                NextAttemptAt = null,
            };
        }, cancellationToken).ConfigureAwait(false);

        return updated is not null;
    }

    /// <inheritdoc />
    public async ValueTask<bool> RetryAsync(
        AgentRunLease lease,
        AgentRunFailure failure,
        TimeSpan retryDelay,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(failure);
        ArgumentOutOfRangeException.ThrowIfLessThan(retryDelay, TimeSpan.Zero);

        var now = TruncateToMicroseconds(_timeProvider.GetUtcNow());
        var updated = await MutateAsync(lease.RunId, record =>
        {
            if (!IsCurrentLease(record, lease, now))
                return null;

            if (record.CancellationRequested)
                return SetTerminal(record, AgentRunStatus.Cancelled, failureMessage: null, now);
            if (IsPastDeadline(record, now))
                return SetTerminal(record, AgentRunStatus.DeadlineExceeded,
                    "The run deadline elapsed during execution.", now);

            // P3: retries stop at MaxAttempts or on a non-retryable failure, and each attempt records its failure.
            var failed = record with
            {
                FailureCount = record.FailureCount + 1,
                FailureCode = failure.Code,
                FailureMessage = failure.Message,
            };

            if (!failure.Retryable || failed.FailureCount >= failed.Request.MaxAttempts)
                return SetTerminal(failed, AgentRunStatus.Failed, failure.Message, now);

            return ClearLease(failed with
            {
                Status = AgentRunStatus.RetryScheduled,
                NextAttemptAt = now.Add(retryDelay),
                UpdatedAt = now,
            });
        }, cancellationToken).ConfigureAwait(false);

        return updated is not null;
    }

    /// <inheritdoc />
    public async ValueTask<bool> FailAsync(
        AgentRunLease lease,
        AgentRunFailure failure,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(failure);

        var now = TruncateToMicroseconds(_timeProvider.GetUtcNow());
        var updated = await MutateAsync(lease.RunId, record =>
        {
            if (!IsCurrentLease(record, lease, now))
                return null;

            if (record.CancellationRequested)
                return SetTerminal(record, AgentRunStatus.Cancelled, failureMessage: null, now);
            if (IsPastDeadline(record, now))
                return SetTerminal(record, AgentRunStatus.DeadlineExceeded, failure.Message, now);

            return SetTerminal(
                record with
                {
                    FailureCount = record.FailureCount + 1,
                    FailureCode = failure.Code,
                    FailureMessage = failure.Message,
                },
                AgentRunStatus.Failed,
                failure.Message,
                now);
        }, cancellationToken).ConfigureAwait(false);

        return updated is not null;
    }

    /// <inheritdoc />
    public async ValueTask<bool> CancelAsync(string runId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        var now = TruncateToMicroseconds(_timeProvider.GetUtcNow());
        var updated = await MutateAsync(runId, record =>
        {
            // P5: waiting runs are cancellable too.
            if (IsTerminal(record.Status))
                return null;

            // P4: a leased run is not cancelled behind its worker's back; renewal reports the request.
            return record.Status == AgentRunStatus.Leased
                ? record with { CancellationRequested = true, UpdatedAt = now }
                : SetTerminal(record with { CancellationRequested = true }, AgentRunStatus.Cancelled, null, now);
        }, cancellationToken).ConfigureAwait(false);

        return updated is not null;
    }

    /// <summary>
    /// Transitions any <see cref="AgentRunStatus.WaitingForInput"/> runs whose deadline has elapsed
    /// to <see cref="AgentRunStatus.DeadlineExceeded"/> and returns the number of expired runs.
    /// </summary>
    public async ValueTask<int> ExpireWaitingRunsAsync(
        DateTimeOffset? now = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveNow = TruncateToMicroseconds(now ?? _timeProvider.GetUtcNow());
        var expired = 0;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        while (true)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var select = new NpgsqlCommand("""
                SELECT run_id, record_json::text FROM agent_runs
                WHERE status = $1 AND deadline_at IS NOT NULL AND deadline_at <= $2
                LIMIT $3
                FOR UPDATE SKIP LOCKED;
                """, connection, transaction);
            select.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.WaitingForInput });
            select.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = effectiveNow });
            select.Parameters.Add(new NpgsqlParameter<int> { TypedValue = ExpiryBatchSize });

            var rows = new List<(string RunId, string Json)>();
            await using (var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    rows.Add((reader.GetString(0), reader.GetString(1)));
            }

            foreach (var (runId, json) in rows)
            {
                var record = JsonSerializer.Deserialize(json, _recordTypeInfo)
                    ?? throw new InvalidOperationException($"Run '{runId}' could not be deserialized.");
                var expiredRecord = SetTerminal(record, AgentRunStatus.DeadlineExceeded,
                    "The run deadline elapsed while waiting for input.", effectiveNow);
                await WriteAsync(connection, transaction, expiredRecord, fencingToken: null, cancellationToken)
                    .ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            expired += rows.Count;
            if (rows.Count < ExpiryBatchSize)
                return expired;
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // Shared lifecycle transitions (mirrors SqliteAgentRunBackend, RFC 0011 §6.2)
    // ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Locks the run row, applies <paramref name="transition"/>, and writes the column projection with the JSON
    /// record in one transaction. Returns the stored record after the change, or null when nothing changed.
    /// </summary>
    private async ValueTask<AgentRunRecord?> MutateAsync(
        string runId,
        Func<AgentRunRecord, AgentRunRecord?> transition,
        CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var stored = await ReadLockedAsync(connection, transaction, runId, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var updated = transition(stored.Value.Record);
        if (updated is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        await WriteAsync(connection, transaction, updated, fencingToken: null, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        if (updated.Status == AgentRunStatus.Queued)
            await NotifyRunAvailableAsync(updated.RunId, cancellationToken).ConfigureAwait(false);

        return updated;
    }

    private async ValueTask<(AgentRunRecord Record, long FencingToken)?> ReadLockedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string runId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT record_json::text, fencing_token FROM agent_runs WHERE run_id = $1 FOR UPDATE;", connection, transaction);
        cmd.Parameters.AddWithValue(runId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;

        var record = JsonSerializer.Deserialize(reader.GetString(0), _recordTypeInfo)
            ?? throw new InvalidOperationException($"Run '{runId}' could not be deserialized.");
        return (record, reader.GetInt64(1));
    }

    /// <summary>
    /// Writes the row from <paramref name="record"/>. The <c>fencing_token</c> column is monotonic: it is only
    /// advanced (on claim), never reset, so a reclaimed run always gets a larger token than the worker it replaced.
    /// </summary>
    private async ValueTask WriteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        AgentRunRecord record,
        long? fencingToken,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            UPDATE agent_runs
            SET status = $1,
                deadline_at = $2,
                next_attempt_at = $3,
                lease_expires_at = $4,
                fencing_token = COALESCE($5::bigint, fencing_token),
                record_json = $6::jsonb
            WHERE run_id = $7;
            """, connection, transaction);
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)record.Status });
        cmd.Parameters.Add(TimestampParameter(record.Request.Deadline));
        cmd.Parameters.Add(TimestampParameter(record.NextAttemptAt));
        cmd.Parameters.Add(TimestampParameter(record.LeaseExpiresAt));
        cmd.Parameters.Add(new NpgsqlParameter<long?> { TypedValue = fencingToken });
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(record, _recordTypeInfo));
        cmd.Parameters.AddWithValue(record.RunId);

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<(AgentRunRecord Record, long FencingToken)?> FindClaimCandidateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DateTimeOffset now,
        AgentRunClaimFilter? filter,
        string[]? handlerFilter,
        List<string> skipped,
        CancellationToken cancellationToken)
    {
        // Fairness without a per-row correlated count: take a bounded window of the oldest claimable runs in index
        // order, then order that window by each scope's lease count. Scanning a whole queue to find the quietest scope
        // made every claim O(queue depth).
        for (var attempt = 0; attempt < ClaimLockAttempts; attempt++)
        {
        await using var cmd = new NpgsqlCommand("""
            WITH leased_scopes AS (
                SELECT scope_key, COUNT(*)::int AS leased
                FROM agent_runs
                WHERE status = $3 AND lease_expires_at > $2
                GROUP BY scope_key
            ),
            candidates AS (
                -- Two ordered index scans, not one filtered sort: fresh submissions (next_attempt_at NULL) and
                -- promoted retries (next_attempt_at set) each have their own partial index, so finding the window
                -- costs the window, not the backlog.
                (SELECT r.run_id, r.scope_key, r.created_at
                 FROM agent_runs r
                 WHERE r.status = $1 AND r.next_attempt_at IS NULL
                   AND (r.deadline_at IS NULL OR r.deadline_at > $2)
                   AND ($4::text IS NULL OR r.scope_key = $4::text)
                   AND ($5::text[] IS NULL OR COALESCE(r.record_json->'request'->>'handlerId', r.record_json->'Request'->>'HandlerId') = ANY($5::text[]))
                   AND ($6::text[] IS NULL OR r.run_id <> ALL($6::text[]))
                 ORDER BY r.created_at, r.run_id
                 LIMIT $7)
                UNION ALL
                (SELECT r.run_id, r.scope_key, r.created_at
                 FROM agent_runs r
                 WHERE r.status = $1 AND r.next_attempt_at IS NOT NULL AND r.next_attempt_at <= $2
                   AND (r.deadline_at IS NULL OR r.deadline_at > $2)
                   AND ($4::text IS NULL OR r.scope_key = $4::text)
                   AND ($5::text[] IS NULL OR COALESCE(r.record_json->'request'->>'handlerId', r.record_json->'Request'->>'HandlerId') = ANY($5::text[]))
                   AND ($6::text[] IS NULL OR r.run_id <> ALL($6::text[]))
                 ORDER BY r.next_attempt_at, r.run_id
                 LIMIT $7)
            )
            SELECT c.run_id
            FROM candidates c
            LEFT JOIN leased_scopes l ON l.scope_key IS NOT DISTINCT FROM c.scope_key
            ORDER BY COALESCE(l.leased, 0) ASC, c.created_at ASC, c.run_id ASC
            LIMIT 1;
            """, connection, transaction);
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Queued });
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Leased });
        cmd.Parameters.AddWithValue((object?)filter?.ScopeKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)handlerFilter ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)(skipped.Count == 0 ? null : skipped.ToArray()) ?? DBNull.Value);
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = ClaimCandidateWindow });

        string runId;
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return null;

            runId = reader.GetString(0);
        }

        // Lock only the chosen run: locking the whole fairness window would make concurrent claimers skip each other
        // and serialize a shard's throughput. If the row went to another claimer, SKIP LOCKED returns nothing and the
        // caller tries the next candidate.
        await using var lockCmd = new NpgsqlCommand("""
            SELECT fencing_token, record_json::text
            FROM agent_runs
            WHERE run_id = $1 AND status = $2
            FOR UPDATE SKIP LOCKED;
            """, connection, transaction);
        lockCmd.Parameters.AddWithValue(runId);
        lockCmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Queued });

        long fencingToken;
        string recordJson;
        await using (var lockReader = await lockCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await lockReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // Another claimer locked this row between selection and locking: exclude it and pick again.
                skipped.Add(runId);
                continue;
            }

            fencingToken = lockReader.GetInt64(0);
            recordJson = lockReader.GetString(1);
        }

        var record = JsonSerializer.Deserialize(recordJson, _recordTypeInfo)
            ?? throw new InvalidOperationException($"Run '{runId}' could not be deserialized.");
        return (record, fencingToken);
        }

        return null;
    }

    /// <summary>How often the expiry/promotion passes run while the queue is busy.</summary>
    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromSeconds(1);

    private long _lastMaintenanceTimestamp;

    /// <summary>True once per <see cref="MaintenanceInterval"/>, so maintenance stays off the claim hot path.</summary>
    private bool IsMaintenanceDue()
    {
        var now = Stopwatch.GetTimestamp();
        var last = Interlocked.Read(ref _lastMaintenanceTimestamp);
        if (last != 0 && Stopwatch.GetElapsedTime(last, now) < MaintenanceInterval)
            return false;

        return Interlocked.CompareExchange(ref _lastMaintenanceTimestamp, now, last) == last;
    }

    private async ValueTask RunMaintenanceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await ExpireStaleLeasesAsync(connection, transaction, now, cancellationToken).ConfigureAwait(false);
        await ExpireOverdueDeadlinesAsync(connection, transaction, now, cancellationToken).ConfigureAwait(false);
        await PromoteDueRetriesAsync(connection, transaction, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Cheap existence probe for the maintenance passes: an idle queue must not pay for three scans per poll, and a
    /// queue with expired leases or due retries must not wait for the maintenance interval.
    /// </summary>
    private static async ValueTask<bool> HasMaintenanceWorkAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM agent_runs WHERE status = $1 AND lease_expires_at <= $2)
                OR EXISTS(SELECT 1 FROM agent_runs WHERE status = $3 AND deadline_at <= $2)
                OR EXISTS(SELECT 1 FROM agent_runs WHERE status = $4 AND next_attempt_at <= $2);
            """, connection, transaction);
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Leased });
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Queued });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.RetryScheduled });

        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false);
    }

    /// <summary>
    /// P3: a lease that expired without acknowledgement consumes the attempt it held, and a worker crash counts as a
    /// failure instead of retrying the same run forever.
    /// </summary>
    private async ValueTask ExpireStaleLeasesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var rows = await ReadExpiredLeasesAsync(connection, transaction, now, cancellationToken).ConfigureAwait(false);
            if (rows.Count == 0)
                return;

            foreach (var (runId, json) in rows)
            {
                var record = JsonSerializer.Deserialize(json, _recordTypeInfo)
                    ?? throw new InvalidOperationException($"Run '{runId}' could not be deserialized.");
                await WriteAsync(connection, transaction, ExpireLease(record, now), fencingToken: null, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (rows.Count < ExpiryBatchSize)
                return;
        }
    }

    private static async ValueTask<List<(string RunId, string Json)>> ReadExpiredLeasesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT run_id, record_json::text
            FROM agent_runs
            WHERE status = $1 AND (lease_expires_at IS NULL OR lease_expires_at <= $2)
            ORDER BY lease_expires_at
            LIMIT $3
            FOR UPDATE SKIP LOCKED;
            """, connection, transaction);
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Leased });
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = ExpiryBatchSize });

        var rows = new List<(string RunId, string Json)>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            rows.Add((reader.GetString(0), reader.GetString(1)));
        return rows;
    }

    private async ValueTask ExpireOverdueDeadlinesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT run_id, record_json::text
            FROM agent_runs
            WHERE status IN ($1, $2, $3)
              AND deadline_at IS NOT NULL
              AND deadline_at <= $4
            LIMIT $5
            FOR UPDATE SKIP LOCKED;
            """, connection, transaction);
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Queued });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.WaitingForInput });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.RetryScheduled });
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = ExpiryBatchSize });

        var rows = new List<(string RunId, string Json)>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                rows.Add((reader.GetString(0), reader.GetString(1)));
        }

        foreach (var (runId, json) in rows)
        {
            var record = JsonSerializer.Deserialize(json, _recordTypeInfo)
                ?? throw new InvalidOperationException($"Run '{runId}' could not be deserialized.");
            var expired = SetTerminal(record, AgentRunStatus.DeadlineExceeded,
                "The run deadline elapsed before execution.", now);
            await WriteAsync(connection, transaction, expired, fencingToken: null, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask PromoteDueRetriesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT run_id, record_json::text
            FROM agent_runs
            WHERE status = $1 AND next_attempt_at IS NOT NULL AND next_attempt_at <= $2
            LIMIT $3
            FOR UPDATE SKIP LOCKED;
            """, connection, transaction);
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.RetryScheduled });
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = ExpiryBatchSize });

        var rows = new List<(string RunId, string Json)>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                rows.Add((reader.GetString(0), reader.GetString(1)));
        }

        foreach (var (runId, json) in rows)
        {
            var record = JsonSerializer.Deserialize(json, _recordTypeInfo)
                ?? throw new InvalidOperationException($"Run '{runId}' could not be deserialized.");
            var queued = record with { Status = AgentRunStatus.Queued, NextAttemptAt = null, UpdatedAt = now };
            await WriteAsync(connection, transaction, queued, fencingToken: null, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask LockScopeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string scopeGroup,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext($1)::bigint);", connection, transaction);
        cmd.Parameters.AddWithValue(scopeGroup);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<int> CountOutstandingAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string? scopeKey,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT COUNT(*)
            FROM agent_runs
            WHERE COALESCE(scope_key, '') = COALESCE($1::text, '')
              AND status NOT IN ($2, $3, $4, $5);
            """, connection, transaction);
        cmd.Parameters.AddWithValue((object?)scopeKey ?? DBNull.Value);
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Succeeded });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Failed });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Cancelled });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.DeadlineExceeded });

        return Convert.ToInt32(
            await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async ValueTask<int> CountLeasedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string? scopeKey,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT COUNT(*)
            FROM agent_runs
            WHERE COALESCE(scope_key, '') = COALESCE($1::text, '')
              AND status = $2
              AND lease_expires_at > $3;
            """, connection, transaction);
        cmd.Parameters.AddWithValue((object?)scopeKey ?? DBNull.Value);
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)AgentRunStatus.Leased });
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });

        return Convert.ToInt32(
            await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private static NpgsqlParameter<DateTimeOffset?> TimestampParameter(DateTimeOffset? value) =>
        new() { TypedValue = value?.ToUniversalTime() };

    private static AgentRunLease ToLease(AgentRunRecord record, long fencingToken)
        => new(
            record.RunId,
            record.Request,
            record.WorkerId!,
            record.LeaseId!,
            fencingToken,
            record.Attempt,
            record.FailureCount,
            record.LeaseExpiresAt!.Value,
            record.CheckpointJson,
            record.ResumeInputJson,
            record.CancellationRequested);

    private static bool IsTerminal(AgentRunStatus status)
        => status is AgentRunStatus.Succeeded or AgentRunStatus.Failed
            or AgentRunStatus.Cancelled or AgentRunStatus.DeadlineExceeded;

    private static bool IsCurrentLease(AgentRunRecord record, AgentRunLease lease, DateTimeOffset now)
        => record.Status == AgentRunStatus.Leased
            && record.LeaseExpiresAt > now
            && record.LeaseId == lease.LeaseId
            && record.WorkerId == lease.WorkerId
            && record.FencingToken == lease.FencingToken;

    private static bool IsPastDeadline(AgentRunRecord record, DateTimeOffset now)
        => record.Request.Deadline is { } deadline && deadline <= now;

    private static AgentRunRecord ExpireLease(AgentRunRecord record, DateTimeOffset now)
    {
        if (record.CancellationRequested)
            return SetTerminal(record, AgentRunStatus.Cancelled, failureMessage: null, now);
        if (IsPastDeadline(record, now))
            return SetTerminal(record, AgentRunStatus.DeadlineExceeded,
                "The run deadline elapsed during execution.", now);

        var failed = record with
        {
            FailureCount = record.FailureCount + 1,
            FailureCode = "lease_expired",
            FailureMessage = "The worker lease expired before the run was acknowledged.",
        };
        if (failed.FailureCount >= failed.Request.MaxAttempts)
        {
            return SetTerminal(failed, AgentRunStatus.Failed, failed.FailureMessage, now)
                with { FailureCode = "lease_expired" };
        }

        return ClearLease(failed with
        {
            Status = AgentRunStatus.RetryScheduled,
            NextAttemptAt = now,
            UpdatedAt = now,
        });
    }

    private static AgentRunRecord SetTerminal(
        AgentRunRecord record,
        AgentRunStatus status,
        string? failureMessage,
        DateTimeOffset now)
        => ClearLease(record with
        {
            Status = status,
            FailureMessage = failureMessage,
            NextAttemptAt = null,
            UpdatedAt = now,
        });

    private static AgentRunRecord ClearLease(AgentRunRecord record)
        => record with
        {
            WorkerId = null,
            LeaseId = null,
            LeaseExpiresAt = null,
            FencingToken = null,
            CancellationRequested = false,
        };

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _listenerGate.Dispose();

        if (_listenerConnection is not null)
        {
            await _listenerConnection.DisposeAsync().ConfigureAwait(false);
            _listenerConnection = null;
        }

        if (_ownsDataSource)
            await _dataSource.DisposeAsync().ConfigureAwait(false);
    }
}
