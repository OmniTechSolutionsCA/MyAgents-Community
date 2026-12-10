using Npgsql;

namespace MyAgents.Postgres.Internal;

/// <summary>
/// Runs schema DDL under a transaction-scoped advisory lock. PostgreSQL's <c>CREATE … IF NOT EXISTS</c> is not safe
/// when several sessions run it at once: the losers fail with <c>23505</c> on the catalog (for example
/// <c>pg_type_typname_nsp_index</c>). Every MyAgents package takes the same lock, so nodes starting together apply
/// schema one at a time and the rest see the objects already created.
/// </summary>
/// <remarks>Compiled into each MyAgents PostgreSQL package from <c>eng/Shared</c>.</remarks>
internal static class PostgresSchemaLock
{
    /// <summary>Advisory lock key shared by all MyAgents schema setup ("MyAgSchm" in ASCII).</summary>
    internal const long Key = 0x4D79_4167_5363_686D;

    public static ValueTask ExecuteAsync(NpgsqlDataSource dataSource, string ddl, CancellationToken cancellationToken)
        => ExecuteAsync(dataSource, async (connection, transaction, token) =>
        {
            await using var command = new NpgsqlCommand(ddl, connection, transaction);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>Runs <paramref name="work"/> inside the schema advisory lock and a transaction.</summary>
    public static async ValueTask ExecuteAsync(
        NpgsqlDataSource dataSource,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, ValueTask> work,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var acquire = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1);", connection, transaction))
        {
            acquire.Parameters.AddWithValue(Key);
            await acquire.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await work(connection, transaction, cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
