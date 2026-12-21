using MyAgents.Core.Environments;
using MyAgents.Runtime.Workers.Postgres;
using Npgsql;
using NUnit.Framework;
using Testcontainers.PostgreSql;

namespace MyAgents.Community.Tests.Conformance;

/// <summary>Runs the execution environment store conformance suite against <see cref="PostgresExecutionEnvironmentStore"/>.</summary>
[TestFixture]
[Category("Docker")]
public sealed class PostgresExecutionEnvironmentStoreConformanceTests : ExecutionEnvironmentStoreConformanceTests
{
    private PostgreSqlContainer _postgres = null!;
    private string _connectionString = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        try
        {
            _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
            await _postgres.StartAsync();
        }
        catch (Exception exception)
        {
            Assert.Ignore($"Docker is not available for Testcontainers: {exception.Message}");
            return;
        }

        _connectionString = _postgres.GetConnectionString();
        await using var store = new PostgresExecutionEnvironmentStore(_connectionString);
        await store.EnsureSchemaAsync();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_postgres is not null)
            await _postgres.DisposeAsync();
    }

    protected override async ValueTask ResetStoreAsync()
    {
        await using var dataSource = NpgsqlDataSource.Create(_connectionString);
        await using var command = dataSource.CreateCommand("TRUNCATE TABLE agent_run_environments;");
        await command.ExecuteNonQueryAsync();
    }

    protected override async ValueTask<IExecutionEnvironmentStore> CreateStoreAsync()
    {
        var store = new PostgresExecutionEnvironmentStore(_connectionString);
        await store.EnsureSchemaAsync();
        return store;
    }
}
