using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MyAgents.Core.Execution;
using MyAgents.Sqlite.Internal;

namespace MyAgents.Runtime.Workers.Sqlite;

/// <summary>
/// SQLite-backed run lifecycle store for durable single-machine deployments and development.
/// </summary>
/// <remarks>
/// Claims are serialized by SQLite write transactions and leases survive process restarts. Use a
/// database on reliable local storage; SQLite is not a distributed database and this adapter does
/// not establish multi-host throughput or availability.
/// </remarks>
public sealed class SqliteAgentRunBackend : IAgentRunBackend, IAgentRunBatchCatalog, IAgentRunBatchController, IAgentRunControlPlane
{
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>How many claimable runs one claim may examine before giving up (all at their scope limit).</summary>
    private const int MaxClaimCandidatesPerCall = 50;

    /// <summary>The component name this backend owns in the <c>myagents_schema</c> table.</summary>
    internal const string SchemaComponent = "runs";

    /// <summary>The schema version this build writes. Version 2 fixes the waiting index and adds the 2.0 indexes.</summary>
    internal const int CurrentSchemaVersion = 2;

    /// <summary>The oldest database version this build can read: 1.6.0 and later.</summary>
    internal const int MinimumCompatibleSchemaVersion = 1;
    private readonly string _connectionString;
    private readonly TimeProvider _timeProvider;
    private readonly AgentRunBackendOptions _options;

    /// <summary>Opens or creates a SQLite run database at the supplied file path.</summary>
    public SqliteAgentRunBackend(string databasePath, TimeProvider? timeProvider = null)
        : this(databasePath, timeProvider, options: null)
    {
    }

    /// <summary>Opens or creates a SQLite run database with optional per-scope limits.</summary>
    public SqliteAgentRunBackend(
        string databasePath,
        TimeProvider? timeProvider,
        AgentRunBackendOptions? options)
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
        _options = options ?? new AgentRunBackendOptions();
        _options.Validate();
        InitializeDatabase();
    }

    /// <inheritdoc />
    public async ValueTask<AgentRunSubmission> SubmitAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken = default)
    {
        ValidateRequest(request);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);

        if (request.IdempotencyKey is not null)
        {
            var existing = await FindByIdempotencyKeyAsync(
                connection,
                transaction,
                request.ScopeKey,
                request.IdempotencyKey,
                cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                var deduplicated = AgentRunIdempotency.Deduplicate(existing.Record.RunId, existing.Record.Request, request);
                transaction.Commit();
                return deduplicated;
            }
        }

        var effectiveOutstandingLimit = request.ScopeKey is not null
            ? await _options.ResolveMaxOutstandingRunsAsync(request.ScopeKey, cancellationToken).ConfigureAwait(false)
            : _options.MaxOutstandingRunsPerScope;

        if (effectiveOutstandingLimit is { } outstandingLimit &&
            await CountOutstandingInScopeAsync(connection, transaction, request.ScopeKey, cancellationToken).ConfigureAwait(false) >= outstandingLimit)
        {
            throw new AgentRunAdmissionRejectedException(request.ScopeKey, outstandingLimit);
        }

        var now = _timeProvider.GetUtcNow();
        var record = new AgentRunRecord(
            Guid.NewGuid().ToString("N"),
            request,
            AgentRunStatus.Queued,
            Attempt: 0,
            FailureCount: 0,
            CreatedAt: now,
            UpdatedAt: now);
        await InsertAsync(connection, transaction, record, cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return new AgentRunSubmission(record.RunId, WasDeduplicated: false);
    }

    /// <inheritdoc />
    public async ValueTask<AgentRunRecord?> GetAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var stored = await FindByIdAsync(connection, transaction: null, runId, cancellationToken).ConfigureAwait(false);
        return stored?.Record;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentRunRecord>> ListRunsAsync(
        AgentRunQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        ConfigureListRunsCommand(command, query);

        var records = new List<AgentRunRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var record = JsonSerializer.Deserialize<AgentRunRecord>(reader.GetString(0), s_jsonOptions)
                ?? throw new InvalidOperationException("A persisted run record could not be deserialized.");
            if (query.HandlerId is not null && !string.Equals(record.Request.HandlerId, query.HandlerId, StringComparison.Ordinal))
                continue;

            records.Add(record);
            if (records.Count >= query.Limit)
                break;
        }

        return records;
    }

    /// <summary>Builds the keyset listing statement for <paramref name="query"/> (exposed for query-plan tests).</summary>
    internal static void ConfigureListRunsCommand(SqliteCommand command, AgentRunQuery query)
    {
        // Only supplied filters become predicates, so SQLite can seek ix_agent_runs_scope_created (or
        // ix_agent_runs_created) and stream rows in ORDER BY order without a temporary sort. HandlerId is filtered by
        // the caller while streaming because it lives only in record_json.
        var sql = new StringBuilder("SELECT record_json FROM agent_runs WHERE 1 = 1");
        if (query.ScopeKey is not null)
        {
            sql.Append(" AND scope_key = $scope_key");
            command.Parameters.AddWithValue("$scope_key", query.ScopeKey);
        }

        if (query.Status is { } status)
        {
            sql.Append(" AND status = $status");
            command.Parameters.AddWithValue("$status", (int)status);
        }

        if (query.CreatedBefore is { } createdBefore)
        {
            command.Parameters.AddWithValue("$created_before", ToTicks(createdBefore));
            if (query.CreatedBeforeRunId is not null)
            {
                sql.Append(" AND (created_ticks, run_id) < ($created_before, $created_before_run_id)");
                command.Parameters.AddWithValue("$created_before_run_id", query.CreatedBeforeRunId);
            }
            else
            {
                sql.Append(" AND created_ticks < $created_before");
            }
        }

        sql.Append(" ORDER BY created_ticks DESC, run_id DESC");
        if (query.HandlerId is null)
        {
            sql.Append(" LIMIT $limit");
            command.Parameters.AddWithValue("$limit", query.Limit);
        }

        command.CommandText = sql.Append(';').ToString();
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentScopeQueueDepth>> GetQueueDepthsAsync(
        string? scopeKey = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                scope_key,
                SUM(CASE WHEN status IN ($queued, $retry) THEN 1 ELSE 0 END) AS queued_count,
                SUM(CASE WHEN status = $leased THEN 1 ELSE 0 END) AS leased_count,
                SUM(CASE WHEN status = $waiting THEN 1 ELSE 0 END) AS waiting_count,
                SUM(CASE WHEN status IN ($failed, $deadline) THEN 1 ELSE 0 END) AS failed_count
            FROM agent_runs
            WHERE scope_key IS NOT NULL
              AND ($scope_key IS NULL OR scope_key = $scope_key)
            GROUP BY scope_key
            ORDER BY scope_key;
            """;
        command.Parameters.AddWithValue("$queued", (int)AgentRunStatus.Queued);
        command.Parameters.AddWithValue("$retry", (int)AgentRunStatus.RetryScheduled);
        command.Parameters.AddWithValue("$leased", (int)AgentRunStatus.Leased);
        command.Parameters.AddWithValue("$waiting", (int)AgentRunStatus.WaitingForInput);
        command.Parameters.AddWithValue("$failed", (int)AgentRunStatus.Failed);
        command.Parameters.AddWithValue("$deadline", (int)AgentRunStatus.DeadlineExceeded);
        command.Parameters.AddWithValue("$scope_key", (object?)scopeKey ?? DBNull.Value);

        var results = new List<AgentScopeQueueDepth>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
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

        return await SubmitAsync(AgentRunReplay.CreateRequest(record, _timeProvider.GetUtcNow()), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<AgentRunReplayBatchResult> ReplayBatchAsync(
        AgentRunQuery filter,
        CancellationToken cancellationToken = default) =>
        AgentRunReplay.ReplayBatchAsync(this, this, filter, _timeProvider.GetUtcNow, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentRunRecord>> GetBatchRunsAsync(
        string batchId,
        CancellationToken cancellationToken = default)
        => await GetBatchRunsAsync(batchId, scopeKey: null, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentRunRecord>> GetBatchRunsAsync(
        string batchId,
        string? scopeKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT record_json FROM agent_runs
            WHERE batch_id = $batch_id
              AND ($scope_key IS NULL OR ifnull(scope_key, '') = $scope_key)
            ORDER BY created_ticks, run_id;
            """;
        command.Parameters.AddWithValue("$batch_id", batchId);
        command.Parameters.AddWithValue("$scope_key", (object?)scopeKey ?? DBNull.Value);
        var records = new List<AgentRunRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var record = JsonSerializer.Deserialize<AgentRunRecord>(reader.GetString(0), s_jsonOptions)
                ?? throw new InvalidOperationException("A persisted run record could not be deserialized.");
            records.Add(record);
        }

        return records;
    }

    /// <inheritdoc />
    public async ValueTask<int> CancelBatchAsync(
        string batchId,
        CancellationToken cancellationToken = default)
        => await CancelBatchAsync(batchId, scopeKey: null, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<int> CancelBatchAsync(
        string batchId,
        string? scopeKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var affectedRuns = await FindManyAsync(
            connection,
            transaction,
            "batch_id = $batch_id AND status NOT IN ($succeeded, $failed, $cancelled, $deadline)" +
            " AND ($scope_key IS NULL OR ifnull(scope_key, '') = $scope_key)",
            command =>
            {
                command.Parameters.AddWithValue("$batch_id", batchId);
                command.Parameters.AddWithValue("$succeeded", (int)AgentRunStatus.Succeeded);
                command.Parameters.AddWithValue("$failed", (int)AgentRunStatus.Failed);
                command.Parameters.AddWithValue("$cancelled", (int)AgentRunStatus.Cancelled);
                command.Parameters.AddWithValue("$deadline", (int)AgentRunStatus.DeadlineExceeded);
                command.Parameters.AddWithValue("$scope_key", (object?)scopeKey ?? DBNull.Value);
            },
            cancellationToken).ConfigureAwait(false);

        var now = _timeProvider.GetUtcNow();
        foreach (var stored in affectedRuns)
        {
            var updated = stored.Record.Status == AgentRunStatus.Leased
                ? stored.Record with { CancellationRequested = true, UpdatedAt = now }
                : SetTerminal(stored.Record, AgentRunStatus.Cancelled, null, now);
            await PersistAsync(connection, transaction, updated, stored.FencingToken, cancellationToken).ConfigureAwait(false);
        }

        transaction.Commit();
        return affectedRuns.Count;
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
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = _timeProvider.GetUtcNow();
        var nowTicks = ToTicks(now);

        var expiredLeases = await FindManyAsync(
            connection,
            transaction,
            "status = $status AND lease_expires_ticks <= $now",
            command =>
            {
                command.Parameters.AddWithValue("$status", (int)AgentRunStatus.Leased);
                command.Parameters.AddWithValue("$now", nowTicks);
            },
            cancellationToken).ConfigureAwait(false);
        foreach (var stored in expiredLeases)
            await PersistAsync(connection, transaction, ExpireLease(stored.Record, now), stored.FencingToken, cancellationToken).ConfigureAwait(false);

        var overdueRuns = await FindManyAsync(
            connection,
            transaction,
            "status IN ($queued, $waiting, $retry) AND deadline_ticks IS NOT NULL AND deadline_ticks <= $now",
            command =>
            {
                command.Parameters.AddWithValue("$queued", (int)AgentRunStatus.Queued);
                command.Parameters.AddWithValue("$waiting", (int)AgentRunStatus.WaitingForInput);
                command.Parameters.AddWithValue("$retry", (int)AgentRunStatus.RetryScheduled);
                command.Parameters.AddWithValue("$now", nowTicks);
            },
            cancellationToken).ConfigureAwait(false);
        foreach (var stored in overdueRuns)
        {
            var expired = SetTerminal(
                stored.Record,
                AgentRunStatus.DeadlineExceeded,
                "The run deadline elapsed before execution.",
                now);
            await PersistAsync(connection, transaction, expired, stored.FencingToken, cancellationToken).ConfigureAwait(false);
        }

        var dueRetries = await FindManyAsync(
            connection,
            transaction,
            "status = $status AND next_attempt_ticks <= $now",
            command =>
            {
                command.Parameters.AddWithValue("$status", (int)AgentRunStatus.RetryScheduled);
                command.Parameters.AddWithValue("$now", nowTicks);
            },
            cancellationToken).ConfigureAwait(false);
        foreach (var stored in dueRetries)
        {
            var queued = stored.Record with
            {
                Status = AgentRunStatus.Queued,
                NextAttemptAt = null,
                UpdatedAt = now,
            };
            await PersistAsync(connection, transaction, queued, stored.FencingToken, cancellationToken).ConfigureAwait(false);
        }

        var scopeLimits = await ResolveScopeLeaseLimitsAsync(connection, transaction, filter, cancellationToken)
            .ConfigureAwait(false);
        var candidate = await FindClaimCandidateAsync(
            connection,
            transaction,
            scopeLimits,
            filter,
            cancellationToken).ConfigureAwait(false);
        if (candidate is null)
        {
            transaction.Commit();
            return null;
        }

        var fencingToken = checked(candidate.FencingToken + 1);
        var expiresAt = now + leaseDuration;
        var claimed = candidate.Record with
        {
            Status = AgentRunStatus.Leased,
            Attempt = candidate.Record.Attempt + 1,
            UpdatedAt = now,
            WorkerId = workerId,
            LeaseId = Guid.NewGuid().ToString("N"),
            FencingToken = fencingToken,
            LeaseExpiresAt = expiresAt,
            CancellationRequested = false,
        };
        await PersistAsync(connection, transaction, claimed, fencingToken, cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return ToLease(claimed, fencingToken);
    }

    /// <inheritdoc />
    public async ValueTask<AgentRunLeaseRenewal> RenewLeaseAsync(
        AgentRunLease lease,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = _timeProvider.GetUtcNow();
        var stored = await FindByIdAsync(connection, transaction, lease.RunId, cancellationToken).ConfigureAwait(false);
        if (stored is null || !IsCurrentLease(stored, lease, now))
        {
            transaction.Commit();
            return new AgentRunLeaseRenewal(false, false);
        }

        if (IsPastDeadline(stored.Record, now))
        {
            var expired = SetTerminal(stored.Record, AgentRunStatus.DeadlineExceeded, "The run deadline elapsed during execution.", now);
            await PersistAsync(connection, transaction, expired, stored.FencingToken, cancellationToken).ConfigureAwait(false);
            transaction.Commit();
            return new AgentRunLeaseRenewal(false, false);
        }

        var expiresAt = now + leaseDuration;
        var renewed = stored.Record with { LeaseExpiresAt = expiresAt, UpdatedAt = now };
        await PersistAsync(connection, transaction, renewed, stored.FencingToken, cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return new AgentRunLeaseRenewal(true, renewed.CancellationRequested, expiresAt);
    }

    /// <inheritdoc />
    public async ValueTask<bool> SaveCheckpointAsync(
        AgentRunLease lease,
        string checkpointJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(checkpointJson);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = _timeProvider.GetUtcNow();
        var stored = await FindByIdAsync(connection, transaction, lease.RunId, cancellationToken).ConfigureAwait(false);
        if (stored is null || !IsCurrentLease(stored, lease, now) ||
            stored.Record.CancellationRequested || IsPastDeadline(stored.Record, now))
        {
            transaction.Commit();
            return false;
        }

        var updated = stored.Record with { CheckpointJson = checkpointJson, UpdatedAt = now };
        await PersistAsync(connection, transaction, updated, stored.FencingToken, cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<bool> CompleteAsync(
        AgentRunLease lease,
        string? outputJson = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = _timeProvider.GetUtcNow();
        var stored = await FindByIdAsync(connection, transaction, lease.RunId, cancellationToken).ConfigureAwait(false);
        if (stored is null || !IsCurrentLease(stored, lease, now))
        {
            transaction.Commit();
            return false;
        }

        var result = stored.Record.CancellationRequested
            ? SetTerminal(stored.Record, AgentRunStatus.Cancelled, null, now)
            : IsPastDeadline(stored.Record, now)
                ? SetTerminal(stored.Record, AgentRunStatus.DeadlineExceeded, "The run deadline elapsed during execution.", now)
                : SetTerminal(stored.Record with { OutputJson = outputJson }, AgentRunStatus.Succeeded, null, now);
        await PersistAsync(connection, transaction, result, stored.FencingToken, cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return true;
    }

    /// <summary>
    /// Transitions any <see cref="AgentRunStatus.WaitingForInput"/> runs whose deadline has elapsed
    /// to <see cref="AgentRunStatus.DeadlineExceeded"/> and returns the number of expired runs.
    /// </summary>
    public async ValueTask<int> ExpireWaitingRunsAsync(
        DateTimeOffset? now = null,
        CancellationToken cancellationToken = default)
    {
        // B6: expiry uses the injected clock, and the record is rewritten whole so the JSON never carries a
        // duplicate (PascalCase) status key alongside the camelCase one.
        var effectiveNow = now ?? _timeProvider.GetUtcNow();

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var expired = await FindManyAsync(
            connection,
            transaction,
            "status = $waitingStatus AND deadline_ticks IS NOT NULL AND deadline_ticks <= $nowTicks",
            command =>
            {
                command.Parameters.AddWithValue("$waitingStatus", (int)AgentRunStatus.WaitingForInput);
                command.Parameters.AddWithValue("$nowTicks", effectiveNow.UtcTicks);
            },
            cancellationToken).ConfigureAwait(false);

        foreach (var stored in expired)
        {
            var record = SetTerminal(
                stored.Record,
                AgentRunStatus.DeadlineExceeded,
                "The run deadline elapsed while waiting for input.",
                effectiveNow);
            await PersistAsync(connection, transaction, record, stored.FencingToken, cancellationToken).ConfigureAwait(false);
        }

        transaction.Commit();
        return expired.Count;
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
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = _timeProvider.GetUtcNow();
        var stored = await FindByIdAsync(connection, transaction, lease.RunId, cancellationToken).ConfigureAwait(false);
        if (stored is null || !IsCurrentLease(stored, lease, now))
        {
            transaction.Commit();
            return false;
        }

        var result = stored.Record.CancellationRequested
            ? SetTerminal(stored.Record, AgentRunStatus.Cancelled, null, now)
            : IsPastDeadline(stored.Record, now)
                ? SetTerminal(stored.Record, AgentRunStatus.DeadlineExceeded, "The run deadline elapsed during execution.", now)
                : stored.Record with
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
        await PersistAsync(connection, transaction, result, stored.FencingToken, cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<bool> ResumeAsync(
        string runId,
        string resumeInputJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(resumeInputJson);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var stored = await FindByIdAsync(connection, transaction, runId, cancellationToken).ConfigureAwait(false);
        if (stored is null || stored.Record.Status != AgentRunStatus.WaitingForInput)
        {
            transaction.Commit();
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        if (IsPastDeadline(stored.Record, now))
        {
            var expired = SetTerminal(stored.Record, AgentRunStatus.DeadlineExceeded, "The run deadline elapsed while waiting for input.", now);
            await PersistAsync(connection, transaction, expired, stored.FencingToken, cancellationToken).ConfigureAwait(false);
            transaction.Commit();
            return false;
        }

        var resumed = stored.Record with
        {
            ResumeInputJson = resumeInputJson,
            PendingInputDescription = null,
            Status = AgentRunStatus.Queued,
            UpdatedAt = now,
        };
        await PersistAsync(connection, transaction, resumed, stored.FencingToken, cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<bool> RetryAsync(
        AgentRunLease lease,
        AgentRunFailure failure,
        TimeSpan retryDelay,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ValidateFailure(failure);
        ArgumentOutOfRangeException.ThrowIfLessThan(retryDelay, TimeSpan.Zero);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = _timeProvider.GetUtcNow();
        var stored = await FindByIdAsync(connection, transaction, lease.RunId, cancellationToken).ConfigureAwait(false);
        if (stored is null || !IsCurrentLease(stored, lease, now))
        {
            transaction.Commit();
            return false;
        }

        if (stored.Record.CancellationRequested)
        {
            var cancelled = SetTerminal(stored.Record, AgentRunStatus.Cancelled, null, now);
            await PersistAsync(connection, transaction, cancelled, stored.FencingToken, cancellationToken).ConfigureAwait(false);
            transaction.Commit();
            return true;
        }
        else if (IsPastDeadline(stored.Record, now))
        {
            var expired = SetTerminal(stored.Record, AgentRunStatus.DeadlineExceeded, "The run deadline elapsed during execution.", now);
            await PersistAsync(connection, transaction, expired, stored.FencingToken, cancellationToken).ConfigureAwait(false);
            transaction.Commit();
            return true;
        }

        var updated = stored.Record with
        {
            FailureCount = stored.Record.FailureCount + 1,
            FailureCode = failure.Code,
            FailureMessage = failure.Message,
        };
        if (!failure.Retryable || updated.FailureCount >= updated.Request.MaxAttempts)
            updated = SetTerminal(updated, AgentRunStatus.Failed, failure.Message, now);
        else
            updated = ClearLease(updated with { Status = AgentRunStatus.RetryScheduled, NextAttemptAt = now + retryDelay, UpdatedAt = now });

        await PersistAsync(connection, transaction, updated, stored.FencingToken, cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<bool> FailAsync(
        AgentRunLease lease,
        AgentRunFailure failure,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ValidateFailure(failure);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = _timeProvider.GetUtcNow();
        var stored = await FindByIdAsync(connection, transaction, lease.RunId, cancellationToken).ConfigureAwait(false);
        if (stored is null || !IsCurrentLease(stored, lease, now))
        {
            transaction.Commit();
            return false;
        }

        var updated = stored.Record.CancellationRequested
            ? SetTerminal(stored.Record, AgentRunStatus.Cancelled, null, now)
            : IsPastDeadline(stored.Record, now)
                ? SetTerminal(stored.Record, AgentRunStatus.DeadlineExceeded, failure.Message, now)
                : SetTerminal(stored.Record with { FailureCode = failure.Code }, AgentRunStatus.Failed, failure.Message, now);
        await PersistAsync(connection, transaction, updated, stored.FencingToken, cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<bool> CancelAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var stored = await FindByIdAsync(connection, transaction, runId, cancellationToken).ConfigureAwait(false);
        if (stored is null || IsTerminal(stored.Record.Status))
        {
            transaction.Commit();
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        var updated = stored.Record.Status == AgentRunStatus.Leased
            ? stored.Record with { CancellationRequested = true, UpdatedAt = now }
            : SetTerminal(stored.Record, AgentRunStatus.Cancelled, null, now);
        await PersistAsync(connection, transaction, updated, stored.FencingToken, cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return true;
    }

    private void InitializeDatabase()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        // PRAGMAs run outside the transaction: journal_mode cannot change inside one.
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
                "agent_runs",
                ApplyRunSchemaStep);
            transaction.Commit();
        }

        using var command = connection.CreateCommand();
        ValidateSharedOptions(connection, command);
    }

    /// <summary>Applies one version of the run schema. Version 1 is the 1.6.0 shape; version 2 adds the 2.0 indexes.</summary>
    private static void ApplyRunSchemaStep(SqliteConnection connection, SqliteTransaction transaction, int version)
    {
        switch (version)
        {
            case 1:
                Execute(connection, transaction, """
                    CREATE TABLE IF NOT EXISTS agent_runs (
                        run_id TEXT PRIMARY KEY,
                        scope_key TEXT NULL,
                        idempotency_key TEXT NULL,
                        batch_id TEXT NULL,
                        case_id TEXT NULL,
                        status INTEGER NOT NULL,
                        created_ticks INTEGER NOT NULL,
                        deadline_ticks INTEGER NULL,
                        next_attempt_ticks INTEGER NULL,
                        lease_expires_ticks INTEGER NULL,
                        fencing_token INTEGER NOT NULL,
                        record_json TEXT NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS ix_agent_runs_waiting_deadline
                        ON agent_runs(deadline_ticks)
                        WHERE status = 3 AND deadline_ticks IS NOT NULL;
                    CREATE TABLE IF NOT EXISTS agent_run_configuration (
                        config_id INTEGER PRIMARY KEY CHECK(config_id = 1),
                        max_outstanding_runs_per_scope INTEGER NULL,
                        max_leased_runs_per_scope INTEGER NULL
                    );
                    CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_runs_idempotency
                        ON agent_runs(ifnull(scope_key, ''), idempotency_key)
                        WHERE idempotency_key IS NOT NULL;
                    CREATE INDEX IF NOT EXISTS ix_agent_runs_queue
                        ON agent_runs(status, created_ticks);
                    CREATE INDEX IF NOT EXISTS ix_agent_runs_lease_expiration
                        ON agent_runs(status, lease_expires_ticks);
                    CREATE INDEX IF NOT EXISTS ix_agent_runs_deadlines
                        ON agent_runs(status, deadline_ticks);
                    CREATE INDEX IF NOT EXISTS ix_agent_runs_retry_schedule
                        ON agent_runs(status, next_attempt_ticks);
                    """);
                EnsureColumnExists(connection, transaction, "batch_id");
                EnsureColumnExists(connection, transaction, "case_id");
                Execute(connection, transaction,
                    "CREATE INDEX IF NOT EXISTS ix_agent_runs_batch ON agent_runs(batch_id, created_ticks, run_id)");
                break;

            case 2:
                // The waiting-deadline index was filtered on RetryScheduled instead of WaitingForInput, and listing
                // pages needed their own indexes.
                Execute(connection, transaction, """
                    DROP INDEX IF EXISTS ix_agent_runs_waiting_deadline;
                    CREATE INDEX IF NOT EXISTS ix_agent_runs_waiting_deadline
                        ON agent_runs(deadline_ticks)
                        WHERE status = 2 AND deadline_ticks IS NOT NULL;
                    CREATE INDEX IF NOT EXISTS ix_agent_runs_scope_created
                        ON agent_runs(scope_key, created_ticks, run_id);
                    CREATE INDEX IF NOT EXISTS ix_agent_runs_created
                        ON agent_runs(created_ticks, run_id);
                    """);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(version), version, "Unknown run schema version.");
        }
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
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

    private static async ValueTask InsertAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        AgentRunRecord record,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO agent_runs (
                run_id, scope_key, idempotency_key, batch_id, case_id, status, created_ticks, deadline_ticks,
                next_attempt_ticks, lease_expires_ticks, fencing_token, record_json)
            VALUES ($run_id, $scope_key, $idempotency_key, $batch_id, $case_id, $status, $created_ticks, $deadline_ticks,
                NULL, NULL, 0, $record_json)
            """;
        AddRecordParameters(command, record, fencingToken: 0);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask PersistAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        AgentRunRecord record,
        long fencingToken,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE agent_runs SET
                scope_key = $scope_key,
                idempotency_key = $idempotency_key,
                batch_id = $batch_id,
                case_id = $case_id,
                status = $status,
                created_ticks = $created_ticks,
                deadline_ticks = $deadline_ticks,
                next_attempt_ticks = $next_attempt_ticks,
                lease_expires_ticks = $lease_expires_ticks,
                fencing_token = $fencing_token,
                record_json = $record_json
            WHERE run_id = $run_id
            """;
        AddRecordParameters(command, record, fencingToken);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new InvalidOperationException($"Run '{record.RunId}' disappeared during a transaction.");
    }

    private static void AddRecordParameters(SqliteCommand command, AgentRunRecord record, long fencingToken)
    {
        command.Parameters.AddWithValue("$run_id", record.RunId);
        command.Parameters.AddWithValue("$scope_key", (object?)record.Request.ScopeKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$idempotency_key", (object?)record.Request.IdempotencyKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$batch_id", (object?)record.Request.BatchId ?? DBNull.Value);
        command.Parameters.AddWithValue("$case_id", (object?)record.Request.CaseId ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", (int)record.Status);
        command.Parameters.AddWithValue("$created_ticks", ToTicks(record.CreatedAt));
        command.Parameters.AddWithValue("$deadline_ticks", (object?)ToTicks(record.Request.Deadline) ?? DBNull.Value);
        command.Parameters.AddWithValue("$next_attempt_ticks", (object?)ToTicks(record.NextAttemptAt) ?? DBNull.Value);
        command.Parameters.AddWithValue("$lease_expires_ticks", (object?)ToTicks(record.LeaseExpiresAt) ?? DBNull.Value);
        command.Parameters.AddWithValue("$fencing_token", fencingToken);
        command.Parameters.AddWithValue("$record_json", JsonSerializer.Serialize(record, s_jsonOptions));
    }

    private static async ValueTask<StoredRun?> FindByIdAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string runId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT record_json, fencing_token FROM agent_runs WHERE run_id = $run_id";
        command.Parameters.AddWithValue("$run_id", runId);
        return await ReadSingleAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<StoredRun?> FindByIdempotencyKeyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string? scopeKey,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT record_json, fencing_token FROM agent_runs
            WHERE ifnull(scope_key, '') = ifnull($scope_key, '') AND idempotency_key = $idempotency_key
            """;
        command.Parameters.AddWithValue("$scope_key", (object?)scopeKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$idempotency_key", idempotencyKey);
        return await ReadSingleAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<List<StoredRun>> FindManyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string predicate,
        Action<SqliteCommand> configure,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT record_json, fencing_token FROM agent_runs WHERE {predicate}";
        configure(command);
        var results = new List<StoredRun>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            results.Add(ParseStoredRun(reader));
        return results;
    }

    /// <summary>
    /// B2: resolves the leased-run limit per scope. A tenant override wins over the global default; a null scope group
    /// falls back to the global limit only.
    /// </summary>
    private async ValueTask<Dictionary<string, int?>?> ResolveScopeLeaseLimitsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        AgentRunClaimFilter? filter,
        CancellationToken cancellationToken)
    {
        if (_options.QuotaProvider is null)
            return null;

        var scopes = await FindManyAsync(
            connection,
            transaction,
            "status IN ($queued, $retry) AND scope_key IS NOT NULL",
            command =>
            {
                command.Parameters.AddWithValue("$queued", (int)AgentRunStatus.Queued);
                command.Parameters.AddWithValue("$retry", (int)AgentRunStatus.RetryScheduled);
            },
            cancellationToken).ConfigureAwait(false);

        var limits = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var stored in scopes)
        {
            var scope = stored.Record.Request.ScopeKey!;
            if (limits.ContainsKey(scope))
                continue;
            if (filter?.ScopeKey is { } required && !string.Equals(scope, required, StringComparison.Ordinal))
                continue;

            limits[scope] = await _options.ResolveMaxLeasedRunsAsync(scope, cancellationToken).ConfigureAwait(false);
        }

        return limits;
    }

    /// <summary>
    /// Returns the oldest claimable run whose scope is below its leased-run limit. The scan is bounded
    /// (<see cref="MaxClaimCandidatesPerCall"/> rows, in index order) and the leased counts come from one aggregate
    /// query, so the cost of a claim does not grow with the queue depth.
    /// </summary>
    private async ValueTask<StoredRun?> FindClaimCandidateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Dictionary<string, int?>? scopeLimits,
        AgentRunClaimFilter? filter,
        CancellationToken cancellationToken)
    {
        var handlerIds = filter?.HandlerIds is { Count: > 0 } ids ? ids.ToArray() : null;
        var predicate = "status = $queued_status AND ($scope_filter IS NULL OR scope_key = $scope_filter)";
        if (handlerIds is not null)
        {
            var placeholders = new List<string>(handlerIds.Length);
            for (var index = 0; index < handlerIds.Length; index++)
                placeholders.Add($"$h{index}");
            predicate += $" AND json_extract(record_json, '$.request.handlerId') IN ({string.Join(", ", placeholders)})";
        }

        var candidates = new List<StoredRun>(MaxClaimCandidatesPerCall);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"""
                SELECT record_json, fencing_token
                FROM agent_runs
                WHERE {predicate}
                ORDER BY created_ticks, run_id
                LIMIT $candidate_limit;
                """;
            command.Parameters.AddWithValue("$queued_status", (int)AgentRunStatus.Queued);
            command.Parameters.AddWithValue("$scope_filter", (object?)filter?.ScopeKey ?? DBNull.Value);
            command.Parameters.AddWithValue("$candidate_limit", MaxClaimCandidatesPerCall);
            if (handlerIds is not null)
            {
                for (var index = 0; index < handlerIds.Length; index++)
                    command.Parameters.AddWithValue($"$h{index}", handlerIds[index]);
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                candidates.Add(ParseStoredRun(reader));
        }

        if (candidates.Count == 0)
            return null;

        var leasedByScope = await CountLeasedByScopeAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

        foreach (var candidate in candidates)
        {
            var scope = candidate.Record.Request.ScopeKey;
            int? limit = scope is not null && scopeLimits is not null && scopeLimits.TryGetValue(scope, out var resolved)
                ? resolved
                : _options.MaxLeasedRunsPerScope;
            var leased = leasedByScope.GetValueOrDefault(scope ?? string.Empty);
            if (limit is { } maxLeased && leased >= maxLeased)
                continue;

            return candidate;
        }

        return null;
    }

    /// <summary>Leased runs per scope group, as one aggregate query rather than a row per leased run.</summary>
    private static async ValueTask<Dictionary<string, int>> CountLeasedByScopeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT ifnull(scope_key, ''), COUNT(*)
            FROM agent_runs
            WHERE status = $leased_status
            GROUP BY 1;
            """;
        command.Parameters.AddWithValue("$leased_status", (int)AgentRunStatus.Leased);

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            counts[reader.GetString(0)] = reader.GetInt32(1);
        return counts;
    }


    private static async ValueTask<int> CountOutstandingInScopeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string? scopeKey,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*) FROM agent_runs
            WHERE ifnull(scope_key, '') = ifnull($scope_key, '')
              AND status NOT IN ($succeeded, $failed, $cancelled, $deadline)
            """;
        command.Parameters.AddWithValue("$scope_key", (object?)scopeKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$succeeded", (int)AgentRunStatus.Succeeded);
        command.Parameters.AddWithValue("$failed", (int)AgentRunStatus.Failed);
        command.Parameters.AddWithValue("$cancelled", (int)AgentRunStatus.Cancelled);
        command.Parameters.AddWithValue("$deadline", (int)AgentRunStatus.DeadlineExceeded);
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }

    private static void EnsureColumnExists(SqliteConnection connection, SqliteTransaction transaction, string columnName)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(agent_runs)";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                return;
        }

        reader.Close();
        command.CommandText = columnName switch
        {
            "batch_id" => "ALTER TABLE agent_runs ADD COLUMN batch_id TEXT NULL",
            "case_id" => "ALTER TABLE agent_runs ADD COLUMN case_id TEXT NULL",
            _ => throw new ArgumentOutOfRangeException(nameof(columnName)),
        };
        command.ExecuteNonQuery();
    }

    private void ValidateSharedOptions(SqliteConnection connection, SqliteCommand command)
    {
        command.Parameters.Clear();
        command.CommandText = """
            INSERT OR IGNORE INTO agent_run_configuration (
                config_id, max_outstanding_runs_per_scope, max_leased_runs_per_scope)
            VALUES (1, $max_outstanding, $max_leased)
            """;
        command.Parameters.AddWithValue("$max_outstanding", (object?)_options.MaxOutstandingRunsPerScope ?? DBNull.Value);
        command.Parameters.AddWithValue("$max_leased", (object?)_options.MaxLeasedRunsPerScope ?? DBNull.Value);
        command.ExecuteNonQuery();

        command.Parameters.Clear();
        command.CommandText = """
            SELECT max_outstanding_runs_per_scope, max_leased_runs_per_scope
            FROM agent_run_configuration WHERE config_id = 1
            """;
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("The SQLite run backend configuration row is missing.");

        int? maxOutstanding = reader.IsDBNull(0) ? null : reader.GetInt32(0);
        int? maxLeased = reader.IsDBNull(1) ? null : reader.GetInt32(1);
        if (maxOutstanding != _options.MaxOutstandingRunsPerScope || maxLeased != _options.MaxLeasedRunsPerScope)
        {
            throw new InvalidOperationException(
                "All SqliteAgentRunBackend instances sharing a database must use the same per-scope run limits.");
        }
    }

    private static async ValueTask<StoredRun?> ReadSingleAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ParseStoredRun(reader) : null;
    }

    private static StoredRun ParseStoredRun(SqliteDataReader reader)
    {
        var record = JsonSerializer.Deserialize<AgentRunRecord>(reader.GetString(0), s_jsonOptions)
            ?? throw new InvalidOperationException("A persisted run record could not be deserialized.");
        return new StoredRun(record, reader.GetInt64(1));
    }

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

    private static bool IsCurrentLease(StoredRun stored, AgentRunLease lease, DateTimeOffset now)
        => stored.Record.Status == AgentRunStatus.Leased &&
            stored.Record.LeaseExpiresAt > now &&
            stored.Record.LeaseId == lease.LeaseId &&
            stored.Record.WorkerId == lease.WorkerId &&
            stored.FencingToken == lease.FencingToken;

    private static AgentRunRecord ExpireLease(AgentRunRecord record, DateTimeOffset now)
    {
        if (record.CancellationRequested)
            return SetTerminal(record, AgentRunStatus.Cancelled, null, now);
        if (IsPastDeadline(record, now))
            return SetTerminal(record, AgentRunStatus.DeadlineExceeded, "The run deadline elapsed during execution.", now);

        var failed = record with
        {
            FailureCount = record.FailureCount + 1,
            FailureCode = "lease_expired",
            FailureMessage = "The worker lease expired before the run was acknowledged.",
        };
        if (failed.FailureCount >= failed.Request.MaxAttempts)
            return SetTerminal(failed, AgentRunStatus.Failed, failed.FailureMessage, now) with { FailureCode = "lease_expired" };
        return ClearLease(failed with { Status = AgentRunStatus.RetryScheduled, NextAttemptAt = now, UpdatedAt = now });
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

    private static bool IsPastDeadline(AgentRunRecord record, DateTimeOffset now)
        => record.Request.Deadline is { } deadline && deadline <= now;

    private static bool IsTerminal(AgentRunStatus status)
        => status is AgentRunStatus.Succeeded or AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.DeadlineExceeded;

    private static long ToTicks(DateTimeOffset value) => value.UtcDateTime.Ticks;

    private static long? ToTicks(DateTimeOffset? value) => value is { } dateTime ? ToTicks(dateTime) : null;

    private static void ValidateRequest(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.HandlerId);
        ArgumentNullException.ThrowIfNull(request.InputJson);
        if (request.IdempotencyKey is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(request.IdempotencyKey);
        if (request.ScopeKey is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(request.ScopeKey);
        if (request.BatchId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(request.BatchId);
        if (request.CaseId is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(request.CaseId);
            if (request.BatchId is null)
                throw new ArgumentException("A case ID requires a batch ID.", nameof(request));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(request.MaxAttempts, 1);
    }

    private static void ValidateFailure(AgentRunFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        ArgumentException.ThrowIfNullOrWhiteSpace(failure.Code);
        ArgumentException.ThrowIfNullOrWhiteSpace(failure.Message);
    }

    private sealed record StoredRun(AgentRunRecord Record, long FencingToken);
}
