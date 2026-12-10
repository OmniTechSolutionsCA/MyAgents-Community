using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers.Postgres;
using Npgsql;
using NUnit.Framework;
using Testcontainers.PostgreSql;

namespace MyAgents.Community.LoadTests;

/// <summary>
/// One PostgreSQL server for the load suite, with a database per scenario so a soak cannot inherit another
/// scenario's backlog. Containers are shared across the tests of a fixture; state never is.
/// </summary>
internal sealed class PostgresLoadServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private readonly PostgreSqlContainer _container;

    private PostgresLoadServer(PostgreSqlContainer container) => _container = container;

    private static JsonTypeInfo<AgentRunRecord> RecordTypeInfo
        => (JsonTypeInfo<AgentRunRecord>)s_jsonOptions.GetTypeInfo(typeof(AgentRunRecord));

    /// <summary>Starts a container, or ignores the test when Docker is unavailable.</summary>
    public static async Task<PostgresLoadServer> StartAsync()
    {
        PostgreSqlContainer container;
        try
        {
            container = new PostgreSqlBuilder("postgres:16-alpine").Build();
            await container.StartAsync();
        }
        catch (Exception exception)
        {
            Assert.Ignore($"Docker is not available for Testcontainers: {exception.Message}");
            throw;
        }

        return new PostgresLoadServer(container);
    }

    /// <summary>Creates an empty database and returns its connection string.</summary>
    public async Task<string> CreateDatabaseAsync(string name)
    {
        await using (var connection = new NpgsqlConnection(_container.GetConnectionString()))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\";", connection);
            await command.ExecuteNonQueryAsync();
        }

        var builder = new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name };
        return builder.ConnectionString;
    }

    /// <summary>Creates a backend over <paramref name="connectionString"/> with the schema already migrated.</summary>
    public static async Task<PostgresAgentRunBackend> CreateBackendAsync(
        string connectionString,
        AgentRunBackendOptions? options = null)
    {
        var backend = new PostgresAgentRunBackend(connectionString, RecordTypeInfo, options: options);
        await backend.EnsureSchemaAsync();
        return backend;
    }

    /// <summary>Counts rows of <c>agent_runs</c> in a status, read directly so the assertion cannot inherit a cache.</summary>
    public static async Task<long> CountAsync(string connectionString, AgentRunStatus status)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT COUNT(*) FROM agent_runs WHERE status = $1;", connection);
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)status });
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    /// <summary>Counts every row in <c>agent_runs</c>.</summary>
    public static async Task<long> CountAllAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT COUNT(*) FROM agent_runs;", connection);
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
