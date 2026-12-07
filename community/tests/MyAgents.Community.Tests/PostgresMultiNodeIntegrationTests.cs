using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using MyAgents.Runtime.Workers.Postgres;
using NUnit.Framework;
using Testcontainers.PostgreSql;

namespace MyAgents.Community.Tests;

[TestFixture]
[Category("Docker")]
public sealed class PostgresMultiNodeIntegrationTests
{
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private PostgreSqlContainer _postgres = null!;
    private string _connectionString = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _postgres = new PostgreSqlBuilder("pgvector/pgvector:pg17")
            .WithDatabase("myagents_test")
            .WithUsername("myagents")
            .WithPassword("myagents_test_pw")
            .Build();
        await _postgres.StartAsync();
        _connectionString = _postgres.GetConnectionString();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_postgres is not null)
        {
            await _postgres.DisposeAsync();
        }
    }

    private static JsonTypeInfo<AgentRunRecord> RecordTypeInfo
        => (JsonTypeInfo<AgentRunRecord>)s_jsonOptions.GetTypeInfo(typeof(AgentRunRecord));

    [Test]
    public async Task PostgresAgentRunBackend_enforces_fair_claiming_and_MaxLeasedRunsPerScope()
    {
        await using var backend = new PostgresAgentRunBackend(
            _connectionString,
            RecordTypeInfo,
            options: new AgentRunBackendOptions { MaxLeasedRunsPerScope = 2 });
        await backend.EnsureSchemaAsync();

        var scopeA = $"fair-a-{Guid.NewGuid():N}";
        var scopeB = $"fair-b-{Guid.NewGuid():N}";

        for (var i = 0; i < 4; i++)
            await backend.SubmitAsync(new AgentRunRequest("h-fair", $"{{\"i\":{i}}}", ScopeKey: scopeA));
        await backend.SubmitAsync(new AgentRunRequest("h-fair", "{\"quiet\":true}", ScopeKey: scopeB));

        var filter = new AgentRunClaimFilter(HandlerIds: ["h-fair"]);
        var l1 = await backend.ClaimAsync("w1", TimeSpan.FromMinutes(1), filter);
        var l2 = await backend.ClaimAsync("w2", TimeSpan.FromMinutes(1), filter);

        Assert.Multiple(() =>
        {
            Assert.That(l1, Is.Not.Null);
            Assert.That(l2, Is.Not.Null);
            Assert.That(new[] { l1!.Request.ScopeKey, l2!.Request.ScopeKey }, Is.EquivalentTo(new[] { scopeA, scopeB }),
                "Fair claiming must schedule quiet scopeB alongside noisy scopeA.");
        });
    }

    [Test]
    public async Task PostgresAgentRunBackend_enforces_MaxOutstandingRunsPerScope_on_SubmitAsync()
    {
        await using var backend = new PostgresAgentRunBackend(
            _connectionString,
            RecordTypeInfo,
            options: new AgentRunBackendOptions { MaxOutstandingRunsPerScope = 2 });
        await backend.EnsureSchemaAsync();

        var scope = $"cap-{Guid.NewGuid():N}";
        await backend.SubmitAsync(new AgentRunRequest("h-cap", "{}", IdempotencyKey: $"k1-{scope}", ScopeKey: scope));
        await backend.SubmitAsync(new AgentRunRequest("h-cap", "{}", IdempotencyKey: $"k2-{scope}", ScopeKey: scope));

        // Duplicate idempotency key still deduplicates instead of rejecting
        var dedup = await backend.SubmitAsync(new AgentRunRequest("h-cap", "{}", IdempotencyKey: $"k1-{scope}", ScopeKey: scope));
        Assert.That(dedup.WasDeduplicated, Is.True);

        // 3rd distinct run exceeds MaxOutstandingRunsPerScope
        Assert.ThrowsAsync<AgentRunAdmissionRejectedException>(async () =>
            await backend.SubmitAsync(new AgentRunRequest("h-cap", "{}", IdempotencyKey: $"k3-{scope}", ScopeKey: scope)));
    }

    [Test]
    public async Task PostgresAgentRunBackend_filters_claims_by_HandlerIds_and_ScopeKey()
    {
        await using var backend = new PostgresAgentRunBackend(_connectionString, RecordTypeInfo);
        await backend.EnsureSchemaAsync();

        var scope = $"route-{Guid.NewGuid():N}";
        var handlerA = $"billing-{Guid.NewGuid():N}";
        var handlerB = $"vision-{Guid.NewGuid():N}";

        await backend.SubmitAsync(new AgentRunRequest(handlerA, "{}", ScopeKey: scope));
        await backend.SubmitAsync(new AgentRunRequest(handlerB, "{}", ScopeKey: scope));

        var visionLease = await backend.ClaimAsync("w-gpu", TimeSpan.FromMinutes(1), new AgentRunClaimFilter([handlerB], scope));
        var visionNone = await backend.ClaimAsync("w-gpu", TimeSpan.FromMinutes(1), new AgentRunClaimFilter([handlerB], scope));

        Assert.Multiple(() =>
        {
            Assert.That(visionLease?.Request.HandlerId, Is.EqualTo(handlerB));
            Assert.That(visionNone, Is.Null);
        });
    }

    [Test]
    public async Task PostgresAgentScheduleStore_two_concurrent_schedulers_submit_at_most_one_run()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        await using var backend = new PostgresAgentRunBackend(_connectionString, RecordTypeInfo, clock);
        await using var store = new PostgresAgentScheduleStore(_connectionString, clock);
        await backend.EnsureSchemaAsync();
        await store.EnsureSchemaAsync();

        var schedId = $"pg-sched-{Guid.NewGuid():N}";
        var handlerId = $"pg-sched-handler-{Guid.NewGuid():N}";

        await store.UpsertAsync(new AgentScheduleDefinition(schedId, "*/15 * * * *", handlerId, "{}"));

        var opts = Options.Create(new AgentRunSchedulerOptions());
        var s1 = new AgentRunSchedulerService(store, backend, opts, NullLogger<AgentRunSchedulerService>.Instance, clock);
        var s2 = new AgentRunSchedulerService(store, backend, opts, NullLogger<AgentRunSchedulerService>.Instance, clock);

        clock.Advance(TimeSpan.FromMinutes(15));
        await Task.WhenAll(s1.TickAsync().AsTask(), s2.TickAsync().AsTask());

        var filter = new AgentRunClaimFilter([handlerId]);
        var first = await backend.ClaimAsync("w1", TimeSpan.FromMinutes(1), filter);
        var second = await backend.ClaimAsync("w2", TimeSpan.FromMinutes(1), filter);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Not.Null);
            Assert.That(second, Is.Null);
        });
    }

    [Test]
    public async Task PostgresAgentRunBackend_control_plane_lists_counts_replays_and_enforces_per_tenant_quotas()
    {
        var scopeFree = $"pg-free-{Guid.NewGuid():N}";
        var scopePro = $"pg-pro-{Guid.NewGuid():N}";
        var quotas = new InMemoryAgentTenantQuotaProvider(
            new Dictionary<string, AgentTenantQuota>
            {
                [scopeFree] = new(MaxOutstandingRuns: 1),
                [scopePro] = new(MaxOutstandingRuns: 3)
            });

        await using var backend = new PostgresAgentRunBackend(
            _connectionString,
            RecordTypeInfo,
            options: new AgentRunBackendOptions { QuotaProvider = quotas });
        await backend.EnsureSchemaAsync();

        var sFree = await backend.SubmitAsync(new AgentRunRequest("h-cp", "{\"tier\":\"free\"}", ScopeKey: scopeFree));
        Assert.ThrowsAsync<AgentRunAdmissionRejectedException>(async () =>
            await backend.SubmitAsync(new AgentRunRequest("h-cp", "{}", ScopeKey: scopeFree)));

        await backend.SubmitAsync(new AgentRunRequest("h-cp", "{\"tier\":\"pro\"}", ScopeKey: scopePro));
        await backend.SubmitAsync(new AgentRunRequest("h-cp", "{\"tier\":\"pro\"}", ScopeKey: scopePro));

        // Fail free run
        var lease = await backend.ClaimAsync("w-cp", TimeSpan.FromMinutes(1), new AgentRunClaimFilter(ScopeKey: scopeFree));
        Assert.That(lease, Is.Not.Null);
        await backend.FailAsync(lease!, new AgentRunFailure("err", "failed", Retryable: false));

        var failed = await backend.ListRunsAsync(new AgentRunQuery(ScopeKey: scopeFree, Status: AgentRunStatus.Failed));
        Assert.That(failed, Has.Count.EqualTo(1));
        Assert.That(failed[0].RunId, Is.EqualTo(sFree.RunId));

        var depths = await backend.GetQueueDepthsAsync(scopeFree);
        Assert.That(depths, Has.Count.EqualTo(1));
        Assert.That(depths[0].FailedCount, Is.EqualTo(1));

        var replayed = await backend.ReplayAsync(sFree.RunId);
        Assert.That(replayed, Is.Not.Null);
        Assert.That(replayed!.RunId, Is.Not.EqualTo(sFree.RunId));
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
