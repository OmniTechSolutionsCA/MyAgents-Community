using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers.Postgres;
using Npgsql;
using NUnit.Framework;
using Testcontainers.PostgreSql;

namespace MyAgents.Community.Tests.Conformance;

/// <summary>
/// Runs the backend conformance suite against <see cref="PostgresAgentRunBackend"/> on a real server, plus the
/// concurrency properties only a multi-process backend can exhibit.
/// </summary>
[TestFixture]
[Category("Docker")]
public sealed class PostgresAgentRunBackendConformanceTests : AgentRunBackendConformanceTests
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

        await using var backend = new PostgresAgentRunBackend(_connectionString, RecordTypeInfo);
        await backend.EnsureSchemaAsync();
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
        await using var command = dataSource.CreateCommand("TRUNCATE TABLE agent_runs;");
        await command.ExecuteNonQueryAsync();
    }

    protected override async ValueTask<IAgentRunBackend> CreateBackendAsync(
        AgentRunBackendOptions? options = null,
        TimeProvider? clock = null)
    {
        var backend = new PostgresAgentRunBackend(_connectionString, RecordTypeInfo, clock, options);
        await backend.EnsureSchemaAsync();
        return backend;
    }

    /// <summary>P6: claimers on different nodes must not each pass the leased limit under READ COMMITTED.</summary>
    [Test]
    public async Task Concurrent_claims_respect_the_leased_limit_for_a_scope()
    {
        const int workers = 6;
        var options = new AgentRunBackendOptions { MaxLeasedRunsPerScope = 2 };
        var submitter = await BackendAsync(options).ConfigureAwait(false);
        for (var i = 0; i < workers; i++)
            await submitter.SubmitAsync(Request(scopeKey: "concurrent-a")).ConfigureAwait(false);

        var leases = await ClaimConcurrentlyAsync(options, "concurrent-a", workers).ConfigureAwait(false);

        Assert.That(leases.Count(lease => lease is not null), Is.EqualTo(2),
            "P6: exactly MaxLeasedRunsPerScope runs may be leased at once.");
    }

    /// <summary>P7: admission must count and insert atomically, so parallel submits cannot exceed the limit.</summary>
    [Test]
    public async Task Concurrent_submits_respect_the_outstanding_limit_for_a_scope()
    {
        const int attempts = 8;
        const int limit = 3;
        var options = new AgentRunBackendOptions { MaxOutstandingRunsPerScope = limit };

        var backends = new List<PostgresAgentRunBackend>();
        try
        {
            for (var i = 0; i < attempts; i++)
                backends.Add((PostgresAgentRunBackend)await CreateBackendAsync(options).ConfigureAwait(false));

            var accepted = await Task.WhenAll(backends.Select(async backend =>
            {
                try
                {
                    await backend.SubmitAsync(Request(scopeKey: "concurrent-b")).ConfigureAwait(false);
                    return true;
                }
                catch (AgentRunAdmissionRejectedException)
                {
                    return false;
                }
            })).ConfigureAwait(false);

            Assert.That(accepted.Count(wasAccepted => wasAccepted), Is.EqualTo(limit),
                "P7: the outstanding-run limit must hold when submissions race.");
        }
        finally
        {
            foreach (var backend in backends)
                await backend.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>P17: a notification sent between waits is not lost, so the caller does not wait out the timeout.</summary>
    [Test]
    public async Task Notification_sent_between_waits_is_observed_immediately()
    {
        var backend = (PostgresAgentRunBackend)await BackendAsync().ConfigureAwait(false);

        // First wait establishes the LISTEN and times out without a notification.
        Assert.That(await backend.WaitForNotificationAsync(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false), Is.False);

        // The notification arrives while nobody is waiting.
        await backend.SubmitAsync(Request()).ConfigureAwait(false);

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var signaled = await backend.WaitForNotificationAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);

        Assert.Multiple(() =>
        {
            Assert.That(signaled, Is.True, "P17: the queued notification must wake the wait.");
            Assert.That(elapsed, Is.LessThan(TimeSpan.FromSeconds(5)),
                "The wait must return at once instead of running to its timeout.");
        });
    }

    private async Task<IReadOnlyList<AgentRunLease?>> ClaimConcurrentlyAsync(
        AgentRunBackendOptions options,
        string scopeKey,
        int workers)
    {
        var backends = new List<PostgresAgentRunBackend>();
        try
        {
            for (var i = 0; i < workers; i++)
                backends.Add((PostgresAgentRunBackend)await CreateBackendAsync(options).ConfigureAwait(false));

            var results = await Task.WhenAll(backends.Select((backend, index) =>
                backend.ClaimAsync($"worker-{index}", TimeSpan.FromMinutes(5), new AgentRunClaimFilter(ScopeKey: scopeKey))
                    .AsTask())).ConfigureAwait(false);
            return results;
        }
        finally
        {
            foreach (var backend in backends)
                await backend.DisposeAsync().ConfigureAwait(false);
        }
    }
}
