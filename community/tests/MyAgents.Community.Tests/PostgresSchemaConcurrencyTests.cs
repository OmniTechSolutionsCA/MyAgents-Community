using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers.Postgres;
using Npgsql;
using NUnit.Framework;
using Testcontainers.PostgreSql;

namespace MyAgents.Community.Tests;

/// <summary>
/// Several nodes start at once and each calls <see cref="PostgresAgentRunBackend.EnsureSchemaAsync"/>. Every call must
/// succeed, on a fresh database and when upgrading one created by 1.6.0.
/// </summary>
[TestFixture]
public sealed class PostgresSchemaConcurrencyTests
{
    private const int Nodes = 12;

    [Test]
    [Category("Docker")]
    public async Task Concurrent_EnsureSchemaAsync_succeeds_on_fresh_and_legacy_databases()
    {
        PostgreSqlContainer container;
        try
        {
            container = new PostgreSqlBuilder("postgres:16-alpine").Build();
            await container.StartAsync();
        }
        catch (Exception ex)
        {
            Assert.Ignore($"Docker is not available for Testcontainers: {ex.Message}");
            return;
        }

        await using (container)
        {
            var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
            var typeInfo = (JsonTypeInfo<AgentRunRecord>)jsonOptions.GetTypeInfo(typeof(AgentRunRecord));

            foreach (var database in new[] { "fresh", "legacy" })
            {
                var admin = new NpgsqlConnectionStringBuilder(container.GetConnectionString());
                await using (var adminSource = NpgsqlDataSource.Create(admin.ConnectionString))
                await using (var create = adminSource.CreateCommand($"CREATE DATABASE {database};"))
                    await create.ExecuteNonQueryAsync();

                var connectionString = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = database }.ConnectionString;
                await using var dataSource = NpgsqlDataSource.Create(connectionString);

                if (database == "legacy")
                {
                    await using (var seed = new PostgresAgentRunBackend(dataSource, typeInfo))
                        await seed.EnsureSchemaAsync();
                    await using var downgrade = dataSource.CreateCommand("""
                        DROP INDEX ux_agent_runs_scope_idempotency;
                        CREATE UNIQUE INDEX ix_agent_runs_idempotency ON agent_runs(idempotency_key) WHERE idempotency_key IS NOT NULL;
                        DROP TABLE IF EXISTS myagents_schema;
                        """);
                    await downgrade.ExecuteNonQueryAsync();
                }

                var results = await Task.WhenAll(Enumerable.Range(0, Nodes).Select(async _ =>
                {
                    try
                    {
                        await using var node = new PostgresAgentRunBackend(connectionString, typeInfo);
                        await node.EnsureSchemaAsync();
                        return null;
                    }
                    catch (Exception ex)
                    {
                        return ex.GetType().Name + ": " + ex.Message;
                    }
                }));

                Assert.That(results.Where(r => r is not null), Is.Empty, $"{database}: every node's EnsureSchemaAsync must succeed");

                await using var backend = new PostgresAgentRunBackend(dataSource, typeInfo);
                var submitted = await backend.SubmitAsync(new AgentRunRequest("h", "{}", IdempotencyKey: "k", ScopeKey: "t"));
                Assert.That(submitted.WasDeduplicated, Is.False, database);
            }
        }
    }
}
