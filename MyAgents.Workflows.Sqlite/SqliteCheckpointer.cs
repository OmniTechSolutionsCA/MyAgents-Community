using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MyAgents.Core.Workflows;

namespace MyAgents.Workflows.Sqlite;

/// <summary>
/// SQLite-backed implementation of <see cref="IWorkflowCheckpointer"/>.
/// Stores workflow snapshots in a local SQLite database for durable persistence.
/// Configures write-ahead logging (WAL) for high throughput.
/// </summary>
/// <remarks>
/// Schema: Creates a "workflow_snapshots" table with columns:
/// - session_id (TEXT PRIMARY KEY)
/// - workflow_id (TEXT)
/// - state_version (INTEGER)
/// - state_json (TEXT)
/// - created_at (TEXT - ISO8601)
/// </remarks>
public sealed partial class SqliteCheckpointer : IWorkflowCheckpointer, IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _tableName;
    private bool _disposed;
    private int _disposeState;

    private readonly SqliteCommand _saveCommand;
    private readonly SqliteParameter _saveSessionId;
    private readonly SqliteParameter _saveWorkflowId;
    private readonly SqliteParameter _saveStateVersion;
    private readonly SqliteParameter _saveStateJson;
    private readonly SqliteParameter _saveCreatedAt;

    private readonly SqliteCommand _loadCommand;
    private readonly SqliteParameter _loadSessionId;

    private readonly SqliteCommand _deleteCommand;
    private readonly SqliteParameter _deleteSessionId;

    /// <param name="databasePath">Path to the SQLite database file.</param>
    /// <param name="tableName">Table name for snapshots (default: "workflow_snapshots").</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="tableName"/> is not a simple identifier. The table name is part of the DDL, so it is validated
    /// rather than interpolated blindly (RFC 0011 S4).
    /// </exception>
    public SqliteCheckpointer(string databasePath, string tableName = "workflow_snapshots")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        if (!IdentifierPattern().IsMatch(tableName))
        {
            throw new ArgumentException(
                $"Table name '{tableName}' is not a valid identifier: use letters, digits and underscores, starting with a letter or underscore.",
                nameof(tableName));
        }

        _tableName = tableName;

        // Build the connection string instead of concatenating it, so a path containing ';' or '=' cannot inject
        // connection-string keywords.
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
        }.ToString());

        try
        {
            _connection.Open();
            InitializeTable();

            _saveCommand = _connection.CreateCommand();
            _saveCommand.CommandText = $"""
                INSERT OR REPLACE INTO {_tableName} (session_id, workflow_id, state_version, state_json, created_at)
                VALUES (@session_id, @workflow_id, @state_version, @state_json, @created_at)
                """;
            _saveSessionId = _saveCommand.Parameters.Add("@session_id", SqliteType.Text);
            _saveWorkflowId = _saveCommand.Parameters.Add("@workflow_id", SqliteType.Text);
            _saveStateVersion = _saveCommand.Parameters.Add("@state_version", SqliteType.Integer);
            _saveStateJson = _saveCommand.Parameters.Add("@state_json", SqliteType.Text);
            _saveCreatedAt = _saveCommand.Parameters.Add("@created_at", SqliteType.Text);
            _saveCommand.Prepare();

            _loadCommand = _connection.CreateCommand();
            _loadCommand.CommandText = $"""
                SELECT session_id, workflow_id, state_version, state_json, created_at
                FROM {_tableName}
                WHERE session_id = @session_id
                """;
            _loadSessionId = _loadCommand.Parameters.Add("@session_id", SqliteType.Text);
            _loadCommand.Prepare();

            _deleteCommand = _connection.CreateCommand();
            _deleteCommand.CommandText = $"DELETE FROM {_tableName} WHERE session_id = @session_id";
            _deleteSessionId = _deleteCommand.Parameters.Add("@session_id", SqliteType.Text);
            _deleteCommand.Prepare();
        }
        catch
        {
            // S4: a failed setup must not leak an open connection.
            _connection.Dispose();
            throw;
        }
    }

    private void InitializeTable()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            CREATE TABLE IF NOT EXISTS {_tableName} (
                session_id TEXT PRIMARY KEY,
                workflow_id TEXT NOT NULL,
                state_version INTEGER NOT NULL,
                state_json TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public async ValueTask SaveAsync(WorkflowSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(snapshot);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _saveSessionId.Value = snapshot.SessionId;
            _saveWorkflowId.Value = snapshot.WorkflowId;
            _saveStateVersion.Value = snapshot.StateVersion;
            _saveStateJson.Value = snapshot.StateJson;
            _saveCreatedAt.Value = DateTimeOffset.UtcNow.ToString("O");

            await _saveCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<WorkflowSnapshot?> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _loadSessionId.Value = sessionId;

            using var reader = await _loadCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return new WorkflowSnapshot(
                    WorkflowId: reader.GetString(1),
                    StateVersion: reader.GetInt32(2),
                    SessionId: reader.GetString(0),
                    StateJson: reader.GetString(3));
            }

            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _deleteSessionId.Value = sessionId;

            await _deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Waits for in-flight operations before releasing the connection, so a concurrent save cannot use disposed
    /// commands or semaphore (RFC 0011 S4).
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        _gate.Wait();
        try
        {
            _disposed = true;
            _saveCommand.Dispose();
            _loadCommand.Dispose();
            _deleteCommand.Dispose();
            _connection.Close();
            _connection.Dispose();
        }
        finally
        {
            _gate.Release();
        }

        _gate.Dispose();
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();
}
