using MyAgents.Core.Execution;
using Npgsql;

namespace MyAgents.Postgres.Internal;

/// <summary>
/// Records and migrates the durable schema version, so a node refuses a database it cannot read instead of corrupting it
/// (RFC 0012 R2). One row per component lives in <c>myagents_schema</c>; every step is transactional, so a crash mid
/// upgrade leaves the database on the previous version.
/// </summary>
/// <remarks>Compiled into each MyAgents PostgreSQL package from <c>eng/Shared</c>.</remarks>
internal static class PostgresSchemaVersion
{
    /// <summary>The version every database created by 1.6.0 or earlier is considered to be at.</summary>
    internal const int Baseline = 1;

    /// <summary>The version a brand-new database starts from: zero steps applied.</summary>
    internal const int Empty = 0;

    /// <summary>
    /// Ensures the component's version row exists and migrates the schema to <paramref name="currentVersion"/>.
    /// </summary>
    /// <param name="connection">Open connection inside the schema advisory lock.</param>
    /// <param name="transaction">Transaction the lock and every step run in.</param>
    /// <param name="component">Component name, for example <c>runs</c>.</param>
    /// <param name="currentVersion">The version this build writes.</param>
    /// <param name="minimumCompatibleVersion">The oldest database version this build can read.</param>
    /// <param name="legacyTable">Table that proves an unstamped database was created by an earlier release.</param>
    /// <param name="stepSql">Returns the DDL for one version. Steps must be idempotent.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The version the database is at after the call.</returns>
    internal static async ValueTask<int> EnsureAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string component,
        int currentVersion,
        int minimumCompatibleVersion,
        string legacyTable,
        Func<int, string> stepSql,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(component);
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumCompatibleVersion, Baseline);
        ArgumentOutOfRangeException.ThrowIfLessThan(currentVersion, minimumCompatibleVersion);

        await using (var create = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS myagents_schema (
                component TEXT PRIMARY KEY,
                version INTEGER NOT NULL,
                updated_at TIMESTAMPTZ NOT NULL
            );
            """, connection, transaction))
        {
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var stored = await ReadVersionAsync(connection, transaction, component, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            // No row yet: a database created before versioning is at the 1.6.0 baseline; a new one starts empty.
            var legacy = await LegacyTableExistsAsync(connection, transaction, legacyTable, cancellationToken)
                .ConfigureAwait(false);
            stored = legacy ? Baseline : Empty;
        }

        // An empty database is not "too old": it has no schema yet, so every step runs. Only a stamped database can be
        // older than this build can read.
        if (stored > currentVersion || (stored != Empty && stored < minimumCompatibleVersion))
            throw new SchemaVersionMismatchException(component, stored.Value, currentVersion, minimumCompatibleVersion);

        for (var version = stored.Value + 1; version <= currentVersion; version++)
        {
            await using var step = new NpgsqlCommand(stepSql(version), connection, transaction);
            await step.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await WriteVersionAsync(connection, transaction, component, currentVersion, cancellationToken).ConfigureAwait(false);
        return currentVersion;
    }

    private static async ValueTask<int?> ReadVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string component,
        CancellationToken cancellationToken)
    {
        await using var read = new NpgsqlCommand(
            "SELECT version FROM myagents_schema WHERE component = $1 FOR UPDATE;", connection, transaction);
        read.Parameters.AddWithValue(component);

        var value = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is int version ? version : null;
    }

    private static async ValueTask<bool> LegacyTableExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string legacyTable,
        CancellationToken cancellationToken)
    {
        await using var probe = new NpgsqlCommand("SELECT to_regclass($1) IS NOT NULL;", connection, transaction);
        probe.Parameters.AddWithValue(legacyTable);
        return await probe.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async ValueTask WriteVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string component,
        int version,
        CancellationToken cancellationToken)
    {
        await using var write = new NpgsqlCommand("""
            INSERT INTO myagents_schema (component, version, updated_at)
            VALUES ($1, $2, now())
            ON CONFLICT (component) DO UPDATE SET version = excluded.version, updated_at = excluded.updated_at;
            """, connection, transaction);
        write.Parameters.AddWithValue(component);
        write.Parameters.AddWithValue(version);
        await write.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
