using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MyAgents.Core;
using MyAgents.Postgres.Internal;
using Npgsql;

namespace MyAgents.Runtime.Workers.Postgres;

/// <summary>
/// PostgreSQL-backed <see cref="ISessionApprovalMemory"/> that persists session-level
/// tool approval grants across horizontally scaled worker nodes.
/// </summary>
public sealed class PostgresSessionApprovalMemory : ISessionApprovalMemory, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;

    /// <summary>Creates a persistent session approval store from a PostgreSQL connection string.</summary>
    public PostgresSessionApprovalMemory(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _ownsDataSource = true;
    }

    /// <summary>Creates a persistent session approval store from an existing <see cref="NpgsqlDataSource"/>.</summary>
    public PostgresSessionApprovalMemory(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _ownsDataSource = false;
    }

    /// <summary>Ensures the <c>session_approval_grants</c> table exists.</summary>
    internal const string SchemaComponent = "approvals";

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
                    "session_approval_grants",
                    static version => version == 1
                        ? """
            CREATE TABLE IF NOT EXISTS session_approval_grants (
                session_id TEXT NOT NULL,
                scope INTEGER NOT NULL,
                tool_name TEXT NOT NULL,
                arguments_hash TEXT NOT NULL,
                status INTEGER NOT NULL,
                decided_at TIMESTAMPTZ NOT NULL,
                decided_by TEXT NULL,
                reason TEXT NULL,
                modified_arguments_json TEXT NULL,
                PRIMARY KEY (session_id, scope, tool_name, arguments_hash)
            );
            """
                        : throw new ArgumentOutOfRangeException(nameof(version), version, "Unknown approvals schema version."),
                    token).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask RecordDecisionAsync(
        ToolApprovalRequest request,
        ToolApprovalDecision decision,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(decision);

        if (decision.Status != ToolApprovalStatus.Approved || decision.Scope == ApprovalScope.Once)
            return;

        var toolName = decision.Scope == ApprovalScope.SessionAlways ? string.Empty : request.ToolName;
        var argsHash = decision.Scope == ApprovalScope.SessionCall ? ComputeHash(request.ArgumentsJson) : string.Empty;

        await using var cmd = _dataSource.CreateCommand("""
            INSERT INTO session_approval_grants (
                session_id, scope, tool_name, arguments_hash,
                status, decided_at, decided_by, reason, modified_arguments_json
            )
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            ON CONFLICT (session_id, scope, tool_name, arguments_hash) DO UPDATE SET
                status = EXCLUDED.status,
                decided_at = EXCLUDED.decided_at,
                decided_by = EXCLUDED.decided_by,
                reason = EXCLUDED.reason,
                modified_arguments_json = EXCLUDED.modified_arguments_json;
            """);
        cmd.Parameters.AddWithValue(request.SessionId);
        cmd.Parameters.AddWithValue((int)decision.Scope);
        cmd.Parameters.AddWithValue(toolName);
        cmd.Parameters.AddWithValue(argsHash);
        cmd.Parameters.AddWithValue((int)decision.Status);
        cmd.Parameters.AddWithValue(decision.DecidedAt);
        cmd.Parameters.AddWithValue((object?)decision.DecidedBy ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)decision.Reason ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)decision.ModifiedArgumentsJson ?? DBNull.Value);

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ToolApprovalDecision?> TryGetGrantedDecisionAsync(
        ToolApprovalRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var argsHash = ComputeHash(request.ArgumentsJson);

        await using var cmd = _dataSource.CreateCommand("""
            SELECT scope, status, decided_at, decided_by, reason, modified_arguments_json
            FROM session_approval_grants
            WHERE session_id = $1
              AND (
                    (scope = $2 AND tool_name = '' AND arguments_hash = '')
                 OR (scope = $3 AND lower(tool_name) = lower($4) AND arguments_hash = '')
                 OR (scope = $5 AND lower(tool_name) = lower($4) AND arguments_hash = $6)
              )
            ORDER BY scope DESC
            LIMIT 1;
            """);
        cmd.Parameters.AddWithValue(request.SessionId);
        cmd.Parameters.AddWithValue((int)ApprovalScope.SessionAlways);
        cmd.Parameters.AddWithValue((int)ApprovalScope.SessionTool);
        cmd.Parameters.AddWithValue(request.ToolName);
        cmd.Parameters.AddWithValue((int)ApprovalScope.SessionCall);
        cmd.Parameters.AddWithValue(argsHash);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;

        var scope = (ApprovalScope)reader.GetInt32(0);
        var status = (ToolApprovalStatus)reader.GetInt32(1);
        var decidedAt = reader.GetFieldValue<DateTimeOffset>(2);
        var decidedBy = reader.IsDBNull(3) ? null : reader.GetString(3);
        var reason = reader.IsDBNull(4) ? null : reader.GetString(4);
        var modifiedArgs = reader.IsDBNull(5) ? null : reader.GetString(5);

        return new ToolApprovalDecision(status, decidedAt, decidedBy, reason, scope, modifiedArgs);
    }

    /// <inheritdoc />
    public async ValueTask ClearSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        await using var cmd = _dataSource.CreateCommand("DELETE FROM session_approval_grants WHERE session_id = $1;");
        cmd.Parameters.AddWithValue(sessionId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string ComputeHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
        => _ownsDataSource ? _dataSource.DisposeAsync() : ValueTask.CompletedTask;
}
