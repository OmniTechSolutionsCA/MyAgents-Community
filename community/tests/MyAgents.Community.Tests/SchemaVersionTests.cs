using Microsoft.Data.Sqlite;
using MyAgents.Core.Execution;
using MyAgents.Postgres.Internal;
using MyAgents.Runtime.Workers.Postgres;
using MyAgents.Runtime.Workers.Sqlite;
using Npgsql;
using NUnit.Framework;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Testcontainers.PostgreSql;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0012 R2: a database records its schema version, is migrated once, and a node refuses a database it cannot read
/// instead of running against it.
/// </summary>
[TestFixture]
public sealed class SqliteSchemaVersionTests
{
    private string _databasePath = null!;

    [SetUp]
    public void SetUp() => _databasePath = Path.Combine(Path.GetTempPath(), $"myagents-schema-{Guid.NewGuid():N}.db");

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = _databasePath + suffix;
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Test]
    public void Fresh_database_records_the_current_version()
    {
        _ = new SqliteAgentRunBackend(_databasePath);

        Assert.That(ReadVersion("runs"), Is.EqualTo(SqliteAgentRunBackend.CurrentSchemaVersion));
    }

    [Test]
    public void Second_startup_migrates_nothing_and_keeps_working()
    {
        var first = new SqliteAgentRunBackend(_databasePath);
        var second = new SqliteAgentRunBackend(_databasePath);

        Assert.Multiple(() =>
        {
            Assert.That(ReadVersion("runs"), Is.EqualTo(SqliteAgentRunBackend.CurrentSchemaVersion));
            Assert.That(
                second.SubmitAsync(new AgentRunRequest("h", "{}")).AsTask().Result.RunId,
                Is.Not.Null,
                "A started backend must still accept runs.");
        });
        _ = first;
    }

    [Test]
    public void Newer_database_is_refused()
    {
        _ = new SqliteAgentRunBackend(_databasePath);
        Execute($"UPDATE myagents_schema SET version = {SqliteAgentRunBackend.CurrentSchemaVersion + 1} WHERE component = 'runs';");

        var exception = Assert.Throws<SchemaVersionMismatchException>(() => new SqliteAgentRunBackend(_databasePath));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Component, Is.EqualTo("runs"));
            Assert.That(exception.DatabaseVersion, Is.EqualTo(SqliteAgentRunBackend.CurrentSchemaVersion + 1));
            Assert.That(exception.CurrentVersion, Is.EqualTo(SqliteAgentRunBackend.CurrentSchemaVersion));
            Assert.That(exception.Message, Does.Contain("Mixed-version clusters are not supported"));
        });
    }

    [Test]
    public void Legacy_database_is_seeded_at_the_baseline_and_upgraded_once()
    {
        // A 1.6.0 database: the run table and its indexes, no version row.
        Execute("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE agent_runs (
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
            CREATE INDEX ix_agent_runs_waiting_deadline
                ON agent_runs(deadline_ticks)
                WHERE status = 3 AND deadline_ticks IS NOT NULL;
            CREATE TABLE agent_run_configuration (
                config_id INTEGER PRIMARY KEY CHECK(config_id = 1),
                max_outstanding_runs_per_scope INTEGER NULL,
                max_leased_runs_per_scope INTEGER NULL
            );
            INSERT INTO agent_runs (run_id, status, created_ticks, fencing_token, record_json)
            VALUES ('legacy-run', 4, 1, 0, '{"RunId":"legacy-run"}');
            """);

        var backend = new SqliteAgentRunBackend(_databasePath);

        Assert.Multiple(() =>
        {
            Assert.That(ReadVersion("runs"), Is.EqualTo(SqliteAgentRunBackend.CurrentSchemaVersion));
            Assert.That(ReadSql("SELECT sql FROM sqlite_master WHERE name = 'ix_agent_runs_waiting_deadline'"),
                Does.Contain("status = 2"),
                "The waiting-deadline index must be rebuilt for waiting runs.");
            Assert.That(backend.GetAsync("legacy-run").AsTask().Result, Is.Not.Null, "Upgrading must not lose rows.");
        });
    }

    [Test]
    public void Every_component_stamps_its_own_version_row()
    {
        _ = new SqliteAgentRunBackend(_databasePath);
        _ = new SqliteAgentScheduleStore(_databasePath);
        _ = new SqliteSessionApprovalMemory($"Data Source={_databasePath};Cache=Shared");
        using var memory = new MyAgents.Memory.Sqlite.SqliteMemoryStore(_databasePath);
        _ = new SqliteExecutionEnvironmentStore(_databasePath);

        Assert.Multiple(() =>
        {
            Assert.That(ReadVersion("runs"), Is.EqualTo(2));
            Assert.That(ReadVersion("schedules"), Is.EqualTo(1));
            Assert.That(ReadVersion("approvals"), Is.EqualTo(1));
            Assert.That(ReadVersion("memory"), Is.EqualTo(1));
            Assert.That(ReadVersion("environments"), Is.EqualTo(1));
        });
    }

    [Test]
    public void Newer_environment_binding_database_is_refused()
    {
        _ = new SqliteExecutionEnvironmentStore(_databasePath);
        Execute("UPDATE myagents_schema SET version = 2 WHERE component = 'environments';");

        var exception = Assert.Throws<SchemaVersionMismatchException>(() =>
            new SqliteExecutionEnvironmentStore(_databasePath));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Component, Is.EqualTo("environments"));
            Assert.That(exception.DatabaseVersion, Is.EqualTo(2));
            Assert.That(exception.CurrentVersion, Is.EqualTo(1));
        });
    }

    private long? ReadVersion(string component) =>
        ReadScalar($"SELECT version FROM myagents_schema WHERE component = '{component}';") as long?;

    private string? ReadSql(string sql) => ReadScalar(sql) as string;

    private object? ReadScalar(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={_databasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={_databasePath};Cache=Shared");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}

/// <summary>RFC 0012 R2 against a real PostgreSQL server, including the mixed-version case.</summary>
[TestFixture]
[Category("Docker")]
public sealed class PostgresSchemaVersionTests
{
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private PostgreSqlContainer _postgres = null!;
    private string _connectionString = null!;

    private static JsonTypeInfo<AgentRunRecord> RecordTypeInfo
        => (JsonTypeInfo<AgentRunRecord>)s_jsonOptions.GetTypeInfo(typeof(AgentRunRecord));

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
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_postgres is not null)
            await _postgres.DisposeAsync();
    }

    [SetUp]
    public async Task SetUp()
    {
        await using var dataSource = NpgsqlDataSource.Create(_connectionString);
        await using var command = dataSource.CreateCommand(
            "DROP TABLE IF EXISTS agent_runs, agent_schedules, model_rate_limit_hits, session_approval_grants, myagents_schema CASCADE;");
        await command.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task Fresh_database_records_the_current_version_and_repeated_startup_is_a_no_op()
    {
        await using (var first = new PostgresAgentRunBackend(_connectionString, RecordTypeInfo))
            await first.EnsureSchemaAsync();

        var afterFirst = await ReadVersionAsync("runs");

        await using (var second = new PostgresAgentRunBackend(_connectionString, RecordTypeInfo))
            await second.EnsureSchemaAsync();

        Assert.Multiple(() =>
        {
            Assert.That(afterFirst, Is.EqualTo(PostgresAgentRunBackend.CurrentSchemaVersion));
            Assert.That(ReadVersionAsync("runs").GetAwaiter().GetResult(), Is.EqualTo(afterFirst),
                "A second startup must not change the version.");
        });
    }

    [Test]
    public async Task Newer_database_is_refused()
    {
        await using (var backend = new PostgresAgentRunBackend(_connectionString, RecordTypeInfo))
            await backend.EnsureSchemaAsync();

        await ExecuteAsync(
            $"UPDATE myagents_schema SET version = {PostgresAgentRunBackend.CurrentSchemaVersion + 1} WHERE component = 'runs';");

        await using var stale = new PostgresAgentRunBackend(_connectionString, RecordTypeInfo);
        var exception = Assert.ThrowsAsync<SchemaVersionMismatchException>(async () => await stale.EnsureSchemaAsync());

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Component, Is.EqualTo("runs"));
            Assert.That(exception.DatabaseVersion, Is.EqualTo(PostgresAgentRunBackend.CurrentSchemaVersion + 1));
            Assert.That(exception.Message, Does.Contain("Upgrade every node"));
        });
    }

    /// <summary>The exact path an older node takes when it starts against a database a newer node migrated.</summary>
    [Test]
    public async Task Older_node_refuses_a_migrated_database()
    {
        await using (var backend = new PostgresAgentRunBackend(_connectionString, RecordTypeInfo))
            await backend.EnsureSchemaAsync();

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        var exception = Assert.ThrowsAsync<SchemaVersionMismatchException>(async () =>
            await PostgresSchemaVersion.EnsureAsync(
                connection,
                transaction,
                "runs",
                currentVersion: 1,
                minimumCompatibleVersion: 1,
                "agent_runs",
                _ => string.Empty,
                CancellationToken.None));

        await transaction.RollbackAsync();
        Assert.That(exception!.DatabaseVersion, Is.EqualTo(PostgresAgentRunBackend.CurrentSchemaVersion));
    }

    [Test]
    public async Task Legacy_database_is_seeded_at_the_baseline_and_upgraded_once()
    {
        // A 1.6.0 database: run table plus its indexes, no version row.
        await ExecuteAsync("""
            CREATE TABLE agent_runs (
                run_id TEXT PRIMARY KEY,
                scope_key TEXT NULL,
                idempotency_key TEXT NULL,
                batch_id TEXT NULL,
                case_id TEXT NULL,
                status INTEGER NOT NULL,
                created_at TIMESTAMPTZ NOT NULL,
                deadline_at TIMESTAMPTZ NULL,
                next_attempt_at TIMESTAMPTZ NULL,
                lease_expires_at TIMESTAMPTZ NULL,
                fencing_token BIGINT NOT NULL DEFAULT 0,
                record_json JSONB NOT NULL
            );
            CREATE INDEX ix_agent_runs_waiting_deadline
                ON agent_runs(deadline_at)
                WHERE status = 3 AND deadline_at IS NOT NULL;
            CREATE UNIQUE INDEX ix_agent_runs_idempotency
                ON agent_runs(idempotency_key)
                WHERE idempotency_key IS NOT NULL;
            INSERT INTO agent_runs (run_id, status, created_at, record_json)
            VALUES ('legacy-run', 4, now(), '{"runId":"legacy-run"}');
            """);

        await using (var backend = new PostgresAgentRunBackend(_connectionString, RecordTypeInfo))
            await backend.EnsureSchemaAsync();

        await using var dataSource = NpgsqlDataSource.Create(_connectionString);
        await using var readIndex = dataSource.CreateCommand(
            "SELECT indexdef FROM pg_indexes WHERE indexname = 'ix_agent_runs_waiting_deadline';");
        var indexDefinition = (string?)await readIndex.ExecuteScalarAsync();

        await using var readRow = dataSource.CreateCommand("SELECT count(*) FROM agent_runs WHERE run_id = 'legacy-run';");
        var rows = (long?)await readRow.ExecuteScalarAsync();

        Assert.Multiple(() =>
        {
            Assert.That(ReadVersionAsync("runs").GetAwaiter().GetResult(),
                Is.EqualTo(PostgresAgentRunBackend.CurrentSchemaVersion));
            Assert.That(indexDefinition, Does.Contain("status = 2"),
                "The waiting-deadline index must be rebuilt for waiting runs.");
            Assert.That(rows, Is.EqualTo(1), "Upgrading must not lose rows.");
        });
    }

    [Test]
    public async Task Every_component_stamps_its_own_version_row()
    {
        await using (var backend = new PostgresAgentRunBackend(_connectionString, RecordTypeInfo))
            await backend.EnsureSchemaAsync();
        await using (var store = new PostgresAgentScheduleStore(_connectionString))
            await store.EnsureSchemaAsync();
        await using (var limiter = new PostgresModelRateLimiter(_connectionString))
            await limiter.EnsureSchemaAsync();
        await using (var approvals = new PostgresSessionApprovalMemory(_connectionString))
            await approvals.EnsureSchemaAsync();
        await using (var environments = new PostgresExecutionEnvironmentStore(_connectionString))
            await environments.EnsureSchemaAsync();

        Assert.Multiple(() =>
        {
            Assert.That(ReadVersionAsync("runs").GetAwaiter().GetResult(), Is.EqualTo(2));
            Assert.That(ReadVersionAsync("schedules").GetAwaiter().GetResult(), Is.EqualTo(1));
            Assert.That(ReadVersionAsync("rate_limit").GetAwaiter().GetResult(), Is.EqualTo(1));
            Assert.That(ReadVersionAsync("approvals").GetAwaiter().GetResult(), Is.EqualTo(1));
            Assert.That(ReadVersionAsync("environments").GetAwaiter().GetResult(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Newer_environment_binding_database_is_refused()
    {
        await using (var store = new PostgresExecutionEnvironmentStore(_connectionString))
            await store.EnsureSchemaAsync();
        await ExecuteAsync("UPDATE myagents_schema SET version = 2 WHERE component = 'environments';");

        await using var stale = new PostgresExecutionEnvironmentStore(_connectionString);
        var exception = Assert.ThrowsAsync<SchemaVersionMismatchException>(async () => await stale.EnsureSchemaAsync());

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Component, Is.EqualTo("environments"));
            Assert.That(exception.DatabaseVersion, Is.EqualTo(2));
            Assert.That(exception.CurrentVersion, Is.EqualTo(1));
        });
    }

    private async Task<int?> ReadVersionAsync(string component)
    {
        await using var dataSource = NpgsqlDataSource.Create(_connectionString);
        await using var command = dataSource.CreateCommand(
            $"SELECT version FROM myagents_schema WHERE component = '{component}';");
        var value = await command.ExecuteScalarAsync();
        return value is null ? null : Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var dataSource = NpgsqlDataSource.Create(_connectionString);
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
