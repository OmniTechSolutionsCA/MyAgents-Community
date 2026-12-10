using System.Text;
using Microsoft.Data.Sqlite;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers.Postgres;
using MyAgents.Runtime.Workers.Sqlite;
using Npgsql;
using NUnit.Framework;
using Testcontainers.PostgreSql;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0010 §6.6 (R10): control-plane listing must walk an index in cursor order (no full scan, no sort), so the cost of
/// a page is proportional to the page size rather than to the table size.
/// </summary>
[TestFixture]
public sealed class ControlPlaneQueryPlanTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public static IEnumerable<TestCaseData> Queries()
    {
        yield return new TestCaseData(new AgentRunQuery(ScopeKey: "a")).SetName("Scope");
        yield return new TestCaseData(new AgentRunQuery(ScopeKey: "a", Status: AgentRunStatus.Failed)).SetName("ScopeAndStatus");
        yield return new TestCaseData(new AgentRunQuery(ScopeKey: "a", CreatedBefore: T0)).SetName("ScopeAndTimestampCursor");
        yield return new TestCaseData(new AgentRunQuery(ScopeKey: "a", CreatedBefore: T0, CreatedBeforeRunId: "r")).SetName("ScopeAndKeysetCursor");
        yield return new TestCaseData(new AgentRunQuery(ScopeKey: "a", HandlerId: "h", Status: AgentRunStatus.Failed, CreatedBefore: T0, CreatedBeforeRunId: "r")).SetName("AllFilters");
        yield return new TestCaseData(new AgentRunQuery()).SetName("Unscoped");
        yield return new TestCaseData(new AgentRunQuery(CreatedBefore: T0, CreatedBeforeRunId: "r")).SetName("UnscopedKeysetCursor");
    }

    [TestCaseSource(nameof(Queries))]
    public void Sqlite_list_query_walks_an_index_in_cursor_order(AgentRunQuery query)
    {
        var path = Path.Combine(Path.GetTempPath(), $"myagents-plan-{Guid.NewGuid():N}.db");
        try
        {
            _ = new SqliteAgentRunBackend(path); // creates the schema
            using var connection = new SqliteConnection($"Data Source={path}");
            connection.Open();
            using var command = connection.CreateCommand();
            SqliteAgentRunBackend.ConfigureListRunsCommand(command, query);
            command.CommandText = "EXPLAIN QUERY PLAN " + command.CommandText;

            var plan = new StringBuilder();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                    plan.AppendLine(reader.GetString(3));
            }

            var text = plan.ToString();
            Assert.Multiple(() =>
            {
                Assert.That(text, Does.Contain("USING INDEX ix_agent_runs_scope_created").Or.Contain("USING INDEX ix_agent_runs_created"), text);
                Assert.That(text, Does.Not.Contain("TEMP B-TREE"), "ORDER BY must be satisfied by the index:\n" + text);
                if (query.ScopeKey is not null)
                    Assert.That(text, Does.Contain("SEARCH"), "A scoped listing must seek, not scan:\n" + text);
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch (IOException) { /* best-effort cleanup */ }
        }
    }

    [Test]
    [Category("Docker")]
    public async Task Postgres_list_query_walks_an_index_in_cursor_order()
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
            await using var dataSource = NpgsqlDataSource.Create(container.GetConnectionString());
            var jsonOptions = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
            {
                TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
            };
            var typeInfo = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<AgentRunRecord>)jsonOptions.GetTypeInfo(typeof(AgentRunRecord));
            await using var backend = new PostgresAgentRunBackend(dataSource, typeInfo);
            await backend.EnsureSchemaAsync();

            await using var connection = await dataSource.OpenConnectionAsync();
            await using (var off = new NpgsqlCommand("SET enable_seqscan = off; SET enable_sort = off;", connection))
                await off.ExecuteNonQueryAsync();

            foreach (var data in Queries())
            {
                var query = (AgentRunQuery)data.Arguments[0]!;
                await using var command = new NpgsqlCommand { Connection = connection };
                PostgresAgentRunBackend.ConfigureListRunsCommand(command, query);
                command.CommandText = "EXPLAIN " + command.CommandText;

                var plan = new StringBuilder();
                await using (var reader = await command.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                        plan.AppendLine(reader.GetString(0));
                }

                var text = plan.ToString();
                Assert.Multiple(() =>
                {
                    Assert.That(text, Does.Contain("Index Scan Backward using ix_agent_runs_scope_created")
                        .Or.Contain("Index Scan Backward using ix_agent_runs_created"), $"{data.TestName}:\n{text}");
                    Assert.That(text, Does.Not.Contain("Sort"), $"{data.TestName}: ORDER BY must come from the index:\n{text}");
                    Assert.That(text, Does.Not.Contain("Seq Scan"), $"{data.TestName}:\n{text}");
                });
            }
        }
    }
}
