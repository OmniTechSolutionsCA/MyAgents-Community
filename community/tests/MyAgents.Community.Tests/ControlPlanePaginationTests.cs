using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers.Postgres;
using MyAgents.Runtime.Workers.Sqlite;
using MyAgents.Testing;
using NUnit.Framework;
using Testcontainers.PostgreSql;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0010 §5.4 (R4): keyset cursor pagination over <see cref="IAgentRunControlPlane.ListRunsAsync"/>
/// must return every run exactly once, even when many runs share the same <see cref="AgentRunRecord.CreatedAt"/>.
/// </summary>
[TestFixture]
public sealed class ControlPlanePaginationTests
{
    private const string Scope = "page-tenant";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public void AgentRunQuery_Validate_rejects_CreatedBeforeRunId_without_CreatedBefore()
    {
        Assert.Throws<ArgumentException>(() => new AgentRunQuery(CreatedBeforeRunId: "run-1").Validate());
        Assert.DoesNotThrow(() => new AgentRunQuery(CreatedBefore: T0, CreatedBeforeRunId: "run-1").Validate());
        Assert.DoesNotThrow(() => new AgentRunQuery(CreatedBefore: T0).Validate());
    }

    [Test]
    public async Task InMemory_keyset_cursor_returns_same_timestamp_runs_exactly_once_in_order()
    {
        var clock = new ManualTimeProvider(T0);
        var backend = new InMemoryAgentRunBackend(timeProvider: clock);

        var expected = await SeedTiedRunsAsync(backend, clock);
        var paged = await PageAllAsync(backend, pageSize: 2);

        AssertExactOrderedPaging(paged, expected);
    }

    [Test]
    public async Task Sqlite_keyset_cursor_returns_same_timestamp_runs_exactly_once_in_order()
    {
        var path = Path.Combine(Path.GetTempPath(), $"myagents-paging-{Guid.NewGuid():N}.db");
        try
        {
            var clock = new ManualTimeProvider(T0);
            var backend = new SqliteAgentRunBackend(path, clock);

            var expected = await SeedTiedRunsAsync(backend, clock);
            var paged = await PageAllAsync(backend, pageSize: 2);

            AssertExactOrderedPaging(paged, expected);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch (IOException) { /* best-effort cleanup */ }
        }
    }

    [Test]
    public async Task TenantScoped_backend_preserves_keyset_cursor()
    {
        var clock = new ManualTimeProvider(T0);
        var inner = new InMemoryAgentRunBackend(timeProvider: clock);
        var scoped = new TenantScopedRunBackend(inner, Scope);

        var expected = await SeedTiedRunsAsync(scoped, clock);
        var paged = await PageAllAsync(scoped, pageSize: 3);

        AssertExactOrderedPaging(paged, expected);
    }

    [Test]
    public async Task CreatedBefore_alone_keeps_exclusive_timestamp_semantics()
    {
        var clock = new ManualTimeProvider(T0);
        var backend = new InMemoryAgentRunBackend(timeProvider: clock);
        await SeedTiedRunsAsync(backend, clock);

        var older = await backend.ListRunsAsync(new AgentRunQuery(ScopeKey: Scope, CreatedBefore: T0.AddMinutes(1)));

        Assert.That(older, Has.Count.EqualTo(5));
        Assert.That(older.All(r => r.CreatedAt == T0), Is.True);
    }

    [Test]
    [Category("Docker")]
    public async Task Postgres_keyset_cursor_returns_same_timestamp_runs_exactly_once()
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
            var clock = new ManualTimeProvider(T0);
            await using var backend = new PostgresAgentRunBackend(container.GetConnectionString(), typeInfo, clock);
            await backend.EnsureSchemaAsync();

            var expected = await SeedTiedRunsAsync(backend, clock);
            var paged = await PageAllAsync(backend, pageSize: 2);

            // Run-id tie order follows the database collation, so assert completeness, uniqueness,
            // and timestamp ordering rather than ordinal run-id order.
            Assert.Multiple(() =>
            {
                Assert.That(paged.Select(r => r.RunId), Is.Unique);
                Assert.That(paged.Select(r => r.RunId), Is.EquivalentTo(expected.Select(r => r.RunId)));
                Assert.That(paged.Select(r => r.CreatedAt), Is.Ordered.Descending);
            });
        }
    }

    /// <summary>
    /// RFC 0010 §6.3 (R7): .NET timestamps carry 100 ns ticks but PostgreSQL <c>timestamptz</c> stores microseconds.
    /// Runs created within the same microsecond, exact ties, and runs one tick apart must still page losslessly, and the
    /// <see cref="AgentRunRecord.CreatedAt"/> handed back as a cursor must round-trip exactly.
    /// </summary>
    [TestCase(1)]
    [TestCase(2)]
    [Category("Docker")]
    public async Task Postgres_keyset_cursor_is_lossless_with_sub_microsecond_timestamps(int pageSize)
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
            var clock = new ManualTimeProvider(T0);
            await using var backend = new PostgresAgentRunBackend(container.GetConnectionString(), typeInfo, clock);
            await backend.EnsureSchemaAsync();

            // Tick offsets (100 ns each): sub-microsecond neighbours (1, 3, 7), an exact tie (7, 7),
            // a microsecond boundary (9 -> 10 -> 11), and a 1-tick gap across it.
            long[] tickOffsets = [0, 1, 3, 7, 7, 9, 10, 11, 25, 25, 26];
            var submitted = new List<string>();
            foreach (var offset in tickOffsets)
            {
                clock.Set(T0.AddTicks(offset));
                submitted.Add((await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: Scope))).RunId);
            }

            var paged = await PageAllAsync(backend, pageSize);

            Assert.Multiple(() =>
            {
                Assert.That(paged.Select(r => r.RunId), Is.Unique);
                Assert.That(paged.Select(r => r.RunId), Is.EquivalentTo(submitted));
                Assert.That(paged.Select(r => r.CreatedAt), Is.Ordered.Descending,
                    "Record timestamps must agree with the database order used by the cursor.");
                Assert.That(paged.Select(r => r.CreatedAt.UtcTicks % TimeSpan.TicksPerMicrosecond), Is.All.Zero,
                    "CreatedAt is normalized to timestamptz precision so cursor values round-trip exactly.");
            });
        }
    }

    /// <summary>
    /// Seeds 5 runs at <see cref="T0"/>, 3 runs at T0+1min (all tied within their timestamp), plus one run for a
    /// different scope. Returns the expected listing for <see cref="Scope"/> in canonical order.
    /// </summary>
    private static async Task<IReadOnlyList<AgentRunRecord>> SeedTiedRunsAsync(IAgentRunBackend backend, ManualTimeProvider clock)
    {
        for (var i = 0; i < 5; i++)
            await backend.SubmitAsync(new AgentRunRequest("h", $"{{\"i\":{i}}}", ScopeKey: Scope));

        clock.Advance(TimeSpan.FromMinutes(1));
        for (var i = 5; i < 8; i++)
            await backend.SubmitAsync(new AgentRunRequest("h", $"{{\"i\":{i}}}", ScopeKey: Scope));

        if (backend is not TenantScopedRunBackend)
            await backend.SubmitAsync(new AgentRunRequest("h", "{}", ScopeKey: "other-tenant"));

        var all = await ((IAgentRunControlPlane)backend).ListRunsAsync(new AgentRunQuery(ScopeKey: Scope, Limit: 1000));
        Assert.That(all, Has.Count.EqualTo(8), "Seed precondition: 8 runs in scope.");
        return all
            .OrderByDescending(r => r.CreatedAt)
            .ThenByDescending(r => r.RunId, StringComparer.Ordinal)
            .ToList();
    }

    private static async Task<List<AgentRunRecord>> PageAllAsync(IAgentRunBackend backend, int pageSize)
    {
        var controlPlane = (IAgentRunControlPlane)backend;
        var results = new List<AgentRunRecord>();
        DateTimeOffset? createdBefore = null;
        string? createdBeforeRunId = null;

        for (var pages = 0; pages < 100; pages++)
        {
            var page = await controlPlane.ListRunsAsync(new AgentRunQuery(
                ScopeKey: Scope,
                Limit: pageSize,
                CreatedBefore: createdBefore,
                CreatedBeforeRunId: createdBeforeRunId));

            results.AddRange(page);
            if (page.Count < pageSize)
                return results;

            createdBefore = page[^1].CreatedAt;
            createdBeforeRunId = page[^1].RunId;
        }

        Assert.Fail("Pagination did not terminate.");
        return results;
    }

    private static void AssertExactOrderedPaging(IReadOnlyList<AgentRunRecord> paged, IReadOnlyList<AgentRunRecord> expected)
    {
        Assert.That(
            paged.Select(r => r.RunId),
            Is.EqualTo(expected.Select(r => r.RunId)),
            "Every run must appear exactly once, in (CreatedAt DESC, RunId DESC) order.");
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;

        public void Set(DateTimeOffset utcNow) => _utcNow = utcNow;
    }
}
