using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MyAgents.Core.Execution;
using Npgsql;

namespace MyAgents.Runtime.Workers.Postgres;

/// <summary>
/// PostgreSQL-backed durable <see cref="IAgentRunBackend"/> supporting multi-node horizontal
/// scaling via <c>FOR UPDATE SKIP LOCKED</c> work claiming and atomic fencing tokens.
/// </summary>
public sealed class PostgresAgentRunBackend : IAgentRunBackend, IAgentRunControlPlane, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;
    private readonly TimeProvider _timeProvider;
    private readonly JsonTypeInfo<AgentRunRecord> _recordTypeInfo;
    private readonly AgentRunBackendOptions _options;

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

    /// <summary>Ensures the <c>agent_runs</c> table and partial indexes exist.</summary>
    public async ValueTask EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        await using var cmd = _dataSource.CreateCommand("""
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
            CREATE INDEX IF NOT EXISTS ix_agent_runs_waiting_deadline
                ON agent_runs(deadline_at)
                WHERE status = 3 AND deadline_at IS NOT NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS ix_agent_runs_idempotency
                ON agent_runs(idempotency_key)
                WHERE idempotency_key IS NOT NULL;
            """);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<AgentRunSubmission> SubmitAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var effectiveOutstandingLimit = request.ScopeKey is not null
            ? await _options.ResolveMaxOutstandingRunsAsync(request.ScopeKey, cancellationToken).ConfigureAwait(false)
            : _options.MaxOutstandingRunsPerScope;

        if (effectiveOutstandingLimit is { } outstandingLimit && request.ScopeKey is not null)
        {
            if (request.IdempotencyKey is not null)
            {
                await using var dedupCheck = _dataSource.CreateCommand(
                    "SELECT run_id FROM agent_runs WHERE idempotency_key = $1 LIMIT 1;");
                dedupCheck.Parameters.AddWithValue(request.IdempotencyKey);
                if (await dedupCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string dedupId)
                    return new AgentRunSubmission(dedupId, WasDeduplicated: true);
            }

            await using var countCmd = _dataSource.CreateCommand("""
                SELECT COUNT(*)
                FROM agent_runs
                WHERE scope_key = $1 AND status IN (0, 1, 3, 4);
                """);
            countCmd.Parameters.AddWithValue(request.ScopeKey);
            var outstanding = await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long count ? count : 0;
            if (outstanding >= outstandingLimit)
                throw new AgentRunAdmissionRejectedException(request.ScopeKey, outstandingLimit);
        }

        var now = _timeProvider.GetUtcNow();
        var runId = Guid.NewGuid().ToString("N");
        var record = new AgentRunRecord(
            runId,
            request,
            AgentRunStatus.Queued,
            Attempt: 0,
            FailureCount: 0,
            CreatedAt: now,
            UpdatedAt: now);

        var recordJson = JsonSerializer.Serialize(record, _recordTypeInfo);

        await using var cmd = _dataSource.CreateCommand("""
            INSERT INTO agent_runs (
                run_id, scope_key, idempotency_key, batch_id, case_id,
                status, created_at, deadline_at, next_attempt_at, fencing_token, record_json
            )
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, 0, $10::jsonb)
            ON CONFLICT (idempotency_key) WHERE idempotency_key IS NOT NULL DO NOTHING
            RETURNING run_id;
            """);
        cmd.Parameters.AddWithValue(runId);
        cmd.Parameters.AddWithValue((object?)request.ScopeKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)request.IdempotencyKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)request.BatchId ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)request.CaseId ?? DBNull.Value);
        cmd.Parameters.AddWithValue((int)AgentRunStatus.Queued);
        cmd.Parameters.AddWithValue(now);
        cmd.Parameters.AddWithValue((object?)request.Deadline ?? DBNull.Value);
        cmd.Parameters.AddWithValue(now);
        cmd.Parameters.AddWithValue(recordJson);

        var inserted = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (inserted is string existingOrNewId)
        {
            await NotifyRunAvailableAsync(existingOrNewId, cancellationToken).ConfigureAwait(false);
            return new AgentRunSubmission(existingOrNewId, WasDeduplicated: false);
        }

        // Idempotency key conflict: fetch existing run_id.
        await using var lookup = _dataSource.CreateCommand("SELECT run_id FROM agent_runs WHERE idempotency_key = $1 LIMIT 1;");
        lookup.Parameters.AddWithValue(request.IdempotencyKey!);
        var existingId = (string)(await lookup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        return new AgentRunSubmission(existingId, WasDeduplicated: true);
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

        await using var cmd = _dataSource.CreateCommand("""
            SELECT record_json::text
            FROM agent_runs
            WHERE ($1::text IS NULL OR scope_key = $1)
              AND ($2::int IS NULL OR status = $2)
              AND ($3::text IS NULL OR record_json->'Request'->>'HandlerId' = $3 OR record_json->'request'->>'handlerId' = $3)
              AND ($4::timestamptz IS NULL
                   OR created_at < $4
                   OR ($5::text IS NOT NULL AND created_at = $4 AND run_id < $5))
            ORDER BY created_at DESC, run_id DESC
            LIMIT $6;
            """);
        cmd.Parameters.AddWithValue((object?)query.ScopeKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue(query.Status is { } s ? (int)s : DBNull.Value);
        cmd.Parameters.AddWithValue((object?)query.HandlerId ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)query.CreatedBefore ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)query.CreatedBeforeRunId ?? DBNull.Value);
        cmd.Parameters.AddWithValue(query.Limit);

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

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentScopeQueueDepth>> GetQueueDepthsAsync(
        string? scopeKey = null,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = _dataSource.CreateCommand("""
            SELECT
                scope_key,
                COUNT(*) FILTER (WHERE status IN (0, 3))::int AS queued_count,
                COUNT(*) FILTER (WHERE status = 1)::int AS leased_count,
                COUNT(*) FILTER (WHERE status = 4)::int AS waiting_count,
                COUNT(*) FILTER (WHERE status IN (5, 7))::int AS failed_count
            FROM agent_runs
            WHERE scope_key IS NOT NULL
              AND ($1::text IS NULL OR scope_key = $1)
            GROUP BY scope_key
            ORDER BY scope_key;
            """);
        cmd.Parameters.AddWithValue((object?)scopeKey ?? DBNull.Value);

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
        if (record is null ||
            record.Status is not (AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.DeadlineExceeded))
        {
            return null;
        }

        return await SubmitAsync(record.Request with { IdempotencyKey = null }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentRunSubmission>> ReplayBatchAsync(
        AgentRunQuery filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var candidates = await ListRunsAsync(filter, cancellationToken).ConfigureAwait(false);
        var submissions = new List<AgentRunSubmission>();
        foreach (var record in candidates)
        {
            if (record.Status is not (AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.DeadlineExceeded))
                continue;

            var replayed = await ReplayAsync(record.RunId, cancellationToken).ConfigureAwait(false);
            if (replayed is not null)
                submissions.Add(replayed);
        }

        return submissions;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentRunRecord>> GetBatchRunsAsync(string batchId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);

        await using var cmd = _dataSource.CreateCommand("SELECT record_json::text FROM agent_runs WHERE batch_id = $1 ORDER BY created_at ASC;");
        cmd.Parameters.AddWithValue(batchId);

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
    public async ValueTask<int> CancelBatchAsync(string batchId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);

        var now = _timeProvider.GetUtcNow();
        await using var cmd = _dataSource.CreateCommand("""
            UPDATE agent_runs
            SET status = $1,
                record_json = jsonb_set(record_json, '{Status}', to_jsonb($1::int))
            WHERE batch_id = $2 AND status IN (0, 1, 3);
            """);
        cmd.Parameters.AddWithValue((int)AgentRunStatus.Cancelled);
        cmd.Parameters.AddWithValue(batchId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for a PostgreSQL <c>NOTIFY myagents_runs_available</c> signal up to <paramref name="timeout"/>,
    /// returning <see langword="true"/> if a notification arrived or <see langword="false"/> on timeout.
    /// </summary>
    public async ValueTask<bool> WaitForNotificationAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var listenCmd = conn.CreateCommand())
        {
            listenCmd.CommandText = "LISTEN myagents_runs_available;";
            await listenCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            await conn.WaitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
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

        var now = _timeProvider.GetUtcNow();
        var leaseExpiresAt = now.Add(leaseDuration);
        var leaseId = Guid.NewGuid().ToString("N");

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var handlerFilter = filter?.HandlerIds is { Count: > 0 } ids ? ids.ToArray() : null;

        await using var selectCmd = conn.CreateCommand();
        selectCmd.Transaction = tx;
        selectCmd.CommandText = """
            WITH active_leases AS (
                SELECT scope_key, COUNT(*) AS cnt
                FROM agent_runs
                WHERE status = 1 AND lease_expires_at > $1 AND scope_key IS NOT NULL
                GROUP BY scope_key
            )
            SELECT r.run_id, r.fencing_token, r.record_json::text
            FROM agent_runs r
            LEFT JOIN active_leases a ON r.scope_key = a.scope_key
            WHERE ((r.status = 0 AND (r.next_attempt_at IS NULL OR r.next_attempt_at <= $1))
                OR (r.status = 1 AND r.lease_expires_at <= $1))
              AND ($2::int IS NULL OR r.scope_key IS NULL OR COALESCE(a.cnt, 0) < $2::int)
              AND ($3::text IS NULL OR r.scope_key = $3::text)
              AND ($4::text[] IS NULL OR COALESCE(r.record_json->'request'->>'handlerId', r.record_json->'Request'->>'HandlerId') = ANY($4::text[]))
            ORDER BY COALESCE(a.cnt, 0) ASC, r.created_at ASC
            FOR UPDATE OF r SKIP LOCKED
            LIMIT 1;
            """;
        selectCmd.Parameters.AddWithValue(now);
        selectCmd.Parameters.AddWithValue((object?)_options.MaxLeasedRunsPerScope ?? DBNull.Value);
        selectCmd.Parameters.AddWithValue((object?)filter?.ScopeKey ?? DBNull.Value);
        selectCmd.Parameters.AddWithValue((object?)handlerFilter ?? DBNull.Value);

        string? runId = null;
        long fencingToken = 0;
        string? recordJson = null;

        await using (var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                runId = reader.GetString(0);
                fencingToken = reader.GetInt64(1);
                recordJson = reader.GetString(2);
            }
        }

        if (runId is null || recordJson is null)
        {
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var record = JsonSerializer.Deserialize(recordJson, _recordTypeInfo)!;
        var nextToken = fencingToken + 1;
        var attempt = record.Attempt + 1;

        var updatedRecord = record with
        {
            Status = AgentRunStatus.Leased,
            Attempt = attempt,
            UpdatedAt = now,
            WorkerId = workerId,
            LeaseId = leaseId,
            LeaseExpiresAt = leaseExpiresAt,
            FencingToken = nextToken
        };

        await using var updateCmd = conn.CreateCommand();
        updateCmd.Transaction = tx;
        updateCmd.CommandText = """
            UPDATE agent_runs
            SET status = $1,
                lease_expires_at = $2,
                fencing_token = $3,
                record_json = $4::jsonb
            WHERE run_id = $5 AND fencing_token = $6;
            """;
        updateCmd.Parameters.AddWithValue((int)AgentRunStatus.Leased);
        updateCmd.Parameters.AddWithValue(leaseExpiresAt);
        updateCmd.Parameters.AddWithValue(nextToken);
        updateCmd.Parameters.AddWithValue(JsonSerializer.Serialize(updatedRecord, _recordTypeInfo));
        updateCmd.Parameters.AddWithValue(runId);
        updateCmd.Parameters.AddWithValue(fencingToken);

        await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new AgentRunLease(
            runId,
            updatedRecord.Request,
            workerId,
            leaseId,
            nextToken,
            attempt,
            updatedRecord.FailureCount,
            leaseExpiresAt,
            updatedRecord.CheckpointJson,
            updatedRecord.ResumeInputJson,
            updatedRecord.CancellationRequested);
    }

    /// <inheritdoc />
    public async ValueTask<AgentRunLeaseRenewal> RenewLeaseAsync(
        AgentRunLease lease,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);

        var now = _timeProvider.GetUtcNow();
        var newExpiry = now.Add(leaseDuration);

        await using var cmd = _dataSource.CreateCommand("""
            UPDATE agent_runs
            SET lease_expires_at = $1
            WHERE run_id = $2 AND fencing_token = $3 AND status = 1;
            """);
        cmd.Parameters.AddWithValue(newExpiry);
        cmd.Parameters.AddWithValue(lease.RunId);
        cmd.Parameters.AddWithValue(lease.FencingToken);

        var rows = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return rows > 0
            ? new AgentRunLeaseRenewal(true, false, newExpiry)
            : new AgentRunLeaseRenewal(false, false, null);
    }

    /// <inheritdoc />
    public async ValueTask<bool> SaveCheckpointAsync(
        AgentRunLease lease,
        string checkpointJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(checkpointJson);

        await using var cmd = _dataSource.CreateCommand("""
            UPDATE agent_runs
            SET record_json = jsonb_set(record_json, '{CheckpointJson}', to_jsonb($1::text))
            WHERE run_id = $2 AND fencing_token = $3 AND status = 1;
            """);
        cmd.Parameters.AddWithValue(checkpointJson);
        cmd.Parameters.AddWithValue(lease.RunId);
        cmd.Parameters.AddWithValue(lease.FencingToken);

        var resumed = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;

        return resumed;
    }

    /// <inheritdoc />
    public async ValueTask<bool> CompleteAsync(
        AgentRunLease lease,
        string? outputJson = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);

        var record = await GetAsync(lease.RunId, cancellationToken).ConfigureAwait(false);
        if (record is null || record.FencingToken != lease.FencingToken)
            return false;

        var now = _timeProvider.GetUtcNow();
        var updated = record with
        {
            Status = AgentRunStatus.Succeeded,
            OutputJson = outputJson,
            UpdatedAt = now,
            WorkerId = null,
            LeaseId = null,
            LeaseExpiresAt = null,
            FencingToken = null
        };

        return await UpdateFencedAsync(lease.RunId, lease.FencingToken, AgentRunStatus.Succeeded, updated, cancellationToken).ConfigureAwait(false);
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

        var record = await GetAsync(lease.RunId, cancellationToken).ConfigureAwait(false);
        if (record is null || record.FencingToken != lease.FencingToken)
            return false;

        var now = _timeProvider.GetUtcNow();
        var updated = record with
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
            CancellationRequested = false
        };

        return await UpdateFencedAsync(lease.RunId, lease.FencingToken, AgentRunStatus.WaitingForInput, updated, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> ResumeAsync(
        string runId,
        string? resumeInputJson = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        var record = await GetAsync(runId, cancellationToken).ConfigureAwait(false);
        if (record is null || record.Status != AgentRunStatus.WaitingForInput)
            return false;

        var now = _timeProvider.GetUtcNow();
        var updated = record with
        {
            Status = AgentRunStatus.Queued,
            ResumeInputJson = resumeInputJson,
            PendingInputDescription = null,
            UpdatedAt = now,
            NextAttemptAt = now
        };

        await using var cmd = _dataSource.CreateCommand("""
            UPDATE agent_runs
            SET status = $1,
                next_attempt_at = $2,
                record_json = $3::jsonb
            WHERE run_id = $4 AND status = 3;
            """);
        cmd.Parameters.AddWithValue((int)AgentRunStatus.Queued);
        cmd.Parameters.AddWithValue(now);
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(updated, _recordTypeInfo));
        cmd.Parameters.AddWithValue(runId);

        var resumed = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        if (resumed)
            await NotifyRunAvailableAsync(runId, cancellationToken).ConfigureAwait(false);

        return resumed;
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

        var record = await GetAsync(lease.RunId, cancellationToken).ConfigureAwait(false);
        if (record is null || record.FencingToken != lease.FencingToken)
            return false;

        var now = _timeProvider.GetUtcNow();
        var nextAttempt = now.Add(retryDelay);
        var updated = record with
        {
            Status = AgentRunStatus.Queued,
            FailureCount = record.FailureCount + 1,
            NextAttemptAt = nextAttempt,
            UpdatedAt = now,
            WorkerId = null,
            LeaseId = null,
            LeaseExpiresAt = null,
            FencingToken = null
        };

        await using var cmd = _dataSource.CreateCommand("""
            UPDATE agent_runs
            SET status = $1,
                next_attempt_at = $2,
                lease_expires_at = NULL,
                record_json = $3::jsonb
            WHERE run_id = $4 AND fencing_token = $5;
            """);
        cmd.Parameters.AddWithValue((int)AgentRunStatus.Queued);
        cmd.Parameters.AddWithValue(nextAttempt);
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(updated, _recordTypeInfo));
        cmd.Parameters.AddWithValue(lease.RunId);
        cmd.Parameters.AddWithValue(lease.FencingToken);

        var resumed = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;

        return resumed;
    }

    /// <inheritdoc />
    public async ValueTask<bool> FailAsync(
        AgentRunLease lease,
        AgentRunFailure failure,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(failure);

        var record = await GetAsync(lease.RunId, cancellationToken).ConfigureAwait(false);
        if (record is null || record.FencingToken != lease.FencingToken)
            return false;

        var now = _timeProvider.GetUtcNow();
        var updated = record with
        {
            Status = AgentRunStatus.Failed,
            FailureCount = record.FailureCount + 1,
            UpdatedAt = now,
            WorkerId = null,
            LeaseId = null,
            LeaseExpiresAt = null,
            FencingToken = null
        };

        return await UpdateFencedAsync(lease.RunId, lease.FencingToken, AgentRunStatus.Failed, updated, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> CancelAsync(string runId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        var record = await GetAsync(runId, cancellationToken).ConfigureAwait(false);
        if (record is null)
            return false;

        var now = _timeProvider.GetUtcNow();
        var updated = record with
        {
            Status = AgentRunStatus.Cancelled,
            CancellationRequested = true,
            UpdatedAt = now
        };

        await using var cmd = _dataSource.CreateCommand("""
            UPDATE agent_runs
            SET status = $1,
                record_json = $2::jsonb
            WHERE run_id = $3 AND status IN (0, 1, 3);
            """);
        cmd.Parameters.AddWithValue((int)AgentRunStatus.Cancelled);
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(updated, _recordTypeInfo));
        cmd.Parameters.AddWithValue(runId);

        var resumed = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        if (resumed)
            await NotifyRunAvailableAsync(runId, cancellationToken).ConfigureAwait(false);

        return resumed;
    }

    /// <summary>
    /// Transitions any <see cref="AgentRunStatus.WaitingForInput"/> runs whose deadline has elapsed
    /// to <see cref="AgentRunStatus.DeadlineExceeded"/> and returns the number of expired runs.
    /// </summary>
    public async ValueTask<int> ExpireWaitingRunsAsync(
        DateTimeOffset? now = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveNow = now ?? _timeProvider.GetUtcNow();

        await using var cmd = _dataSource.CreateCommand("""
            UPDATE agent_runs
            SET status = $1,
                record_json = CASE
                    WHEN record_json ? 'Status' THEN jsonb_set(record_json, '{Status}', to_jsonb($1::int))
                    ELSE jsonb_set(record_json, '{status}', to_jsonb($1::int))
                END
            WHERE status = $2
              AND deadline_at IS NOT NULL
              AND deadline_at <= $3;
            """);
        cmd.Parameters.AddWithValue((int)AgentRunStatus.DeadlineExceeded);
        cmd.Parameters.AddWithValue((int)AgentRunStatus.WaitingForInput);
        cmd.Parameters.AddWithValue(effectiveNow);

        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> UpdateFencedAsync(
        string runId,
        long fencingToken,
        AgentRunStatus status,
        AgentRunRecord updated,
        CancellationToken cancellationToken)
    {
        await using var cmd = _dataSource.CreateCommand("""
            UPDATE agent_runs
            SET status = $1,
                lease_expires_at = NULL,
                record_json = $2::jsonb
            WHERE run_id = $3 AND fencing_token = $4;
            """);
        cmd.Parameters.AddWithValue((int)status);
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(updated, _recordTypeInfo));
        cmd.Parameters.AddWithValue(runId);
        cmd.Parameters.AddWithValue(fencingToken);

        var resumed = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        if (resumed)
            await NotifyRunAvailableAsync(runId, cancellationToken).ConfigureAwait(false);

        return resumed;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
        => _ownsDataSource ? _dataSource.DisposeAsync() : ValueTask.CompletedTask;
}
