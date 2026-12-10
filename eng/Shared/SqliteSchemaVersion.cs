using Microsoft.Data.Sqlite;
using MyAgents.Core.Execution;

namespace MyAgents.Sqlite.Internal;

/// <summary>
/// Records and migrates the durable schema version, so a node refuses a database it cannot read instead of corrupting it
/// (RFC 0012 R2). One row per component lives in <c>myagents_schema</c>; every step runs inside the caller's write
/// transaction, so a crash mid upgrade leaves the database on the previous version.
/// </summary>
/// <remarks>Compiled into each MyAgents SQLite package from <c>eng/Shared</c>.</remarks>
internal static class SqliteSchemaVersion
{
    /// <summary>The version every database created by 1.6.0 or earlier is considered to be at.</summary>
    internal const int Baseline = 1;

    /// <summary>The version a brand-new database starts from: zero steps applied.</summary>
    internal const int Empty = 0;

    /// <summary>Ensures the component's version row exists and migrates the schema to <paramref name="currentVersion"/>.</summary>
    /// <param name="connection">Open connection.</param>
    /// <param name="transaction">Write transaction the steps run in.</param>
    /// <param name="component">Component name, for example <c>runs</c>.</param>
    /// <param name="currentVersion">The version this build writes.</param>
    /// <param name="minimumCompatibleVersion">The oldest database version this build can read.</param>
    /// <param name="legacyTable">Table that proves an unstamped database was created by an earlier release.</param>
    /// <param name="applyStep">Applies one version's migration. Must be idempotent.</param>
    /// <returns>The version the database is at after the call.</returns>
    internal static int Ensure(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string component,
        int currentVersion,
        int minimumCompatibleVersion,
        string legacyTable,
        Action<SqliteConnection, SqliteTransaction, int> applyStep)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(component);
        ArgumentNullException.ThrowIfNull(applyStep);
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumCompatibleVersion, Baseline);
        ArgumentOutOfRangeException.ThrowIfLessThan(currentVersion, minimumCompatibleVersion);

        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS myagents_schema (
                component TEXT PRIMARY KEY,
                version INTEGER NOT NULL,
                updated_at TEXT NOT NULL
            );
            """);

        var stored = ReadVersion(connection, transaction, component)
            ?? (LegacyTableExists(connection, transaction, legacyTable) ? Baseline : Empty);

        // An empty database is not "too old": it has no schema yet, so every step runs. Only a stamped database can be
        // older than this build can read.
        if (stored > currentVersion || (stored != Empty && stored < minimumCompatibleVersion))
            throw new SchemaVersionMismatchException(component, stored, currentVersion, minimumCompatibleVersion);

        for (var version = stored + 1; version <= currentVersion; version++)
            applyStep(connection, transaction, version);

        Execute(
            connection,
            transaction,
            $"INSERT INTO myagents_schema (component, version, updated_at) VALUES ('{component}', {currentVersion}, " +
            $"'{DateTimeOffset.UtcNow:O}') ON CONFLICT(component) DO UPDATE SET version = excluded.version, " +
            "updated_at = excluded.updated_at;");

        return currentVersion;
    }

    private static int? ReadVersion(SqliteConnection connection, SqliteTransaction transaction, string component)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT version FROM myagents_schema WHERE component = $component";
        command.Parameters.AddWithValue("$component", component);
        return command.ExecuteScalar() is long version ? (int)version : null;
    }

    private static bool LegacyTableExists(SqliteConnection connection, SqliteTransaction transaction, string legacyTable)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name";
        command.Parameters.AddWithValue("$name", legacyTable);
        return command.ExecuteScalar() is not null;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
