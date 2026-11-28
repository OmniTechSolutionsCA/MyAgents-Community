using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers.Postgres;
using NUnit.Framework;
using Testcontainers.PostgreSql;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class PostgresWorkerBackendTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    [Test]
    public void PostgresAgentRunBackend_constructor_guards_null_or_empty_arguments()
    {
        var typeInfo = (JsonTypeInfo<AgentRunRecord>)JsonOptions.GetTypeInfo(typeof(AgentRunRecord));

        Assert.Throws<ArgumentNullException>(() => new PostgresAgentRunBackend((string)null!, typeInfo));
        Assert.Throws<ArgumentException>(() => new PostgresAgentRunBackend("   ", typeInfo));
        Assert.Throws<ArgumentNullException>(() => new PostgresAgentRunBackend("Host=localhost;Database=test", null!));
    }

    [Test]
    public void PostgresSessionApprovalMemory_constructor_guards_null_or_empty_connection_string()
    {
        Assert.Throws<ArgumentNullException>(() => new PostgresSessionApprovalMemory((string)null!));
        Assert.Throws<ArgumentException>(() => new PostgresSessionApprovalMemory("   "));
    }

    [Test]
    public async Task DI_extensions_register_Postgres_backend_and_session_approval_memory()
    {
        var typeInfo = (JsonTypeInfo<AgentRunRecord>)JsonOptions.GetTypeInfo(typeof(AgentRunRecord));
        var services = new ServiceCollection();

        services.AddMyAgentsPostgresRunBackend("Host=localhost;Database=myagents", typeInfo);
        services.AddMyAgentsPostgresSessionApprovalMemory("Host=localhost;Database=myagents");

        await using var provider = services.BuildServiceProvider();
        Assert.Multiple(() =>
        {
            Assert.That(provider.GetService<IAgentRunBackend>(), Is.InstanceOf<PostgresAgentRunBackend>());
            Assert.That(provider.GetService<ISessionApprovalMemory>(), Is.InstanceOf<PostgresSessionApprovalMemory>());
        });
    }

    [Test]
    [Category("Docker")]
    public async Task PostgresAgentRunBackend_integration_with_Testcontainers()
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
            var typeInfo = (JsonTypeInfo<AgentRunRecord>)JsonOptions.GetTypeInfo(typeof(AgentRunRecord));
            await using var backend = new PostgresAgentRunBackend(container.GetConnectionString(), typeInfo);
            await backend.EnsureSchemaAsync();

            var sub = await backend.SubmitAsync(new AgentRunRequest("pg-test", "{}"));
            var lease = await backend.ClaimAsync("worker-pg-1", TimeSpan.FromMinutes(1));
            Assert.That(lease, Is.Not.Null);
            Assert.That(lease!.RunId, Is.EqualTo(sub.RunId));

            var completed = await backend.CompleteAsync(lease, "{\"ok\":true}");
            Assert.That(completed, Is.True);
        }
    }

    [Test]
    [Category("Docker")]
    public async Task PostgresAgentRunBackend_WaitForNotificationAsync_wakes_up_on_SubmitAsync()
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
            var typeInfo = (JsonTypeInfo<AgentRunRecord>)JsonOptions.GetTypeInfo(typeof(AgentRunRecord));
            await using var backend = new PostgresAgentRunBackend(container.GetConnectionString(), typeInfo);
            await backend.EnsureSchemaAsync();

            var waitTask = backend.WaitForNotificationAsync(TimeSpan.FromSeconds(5)).AsTask();
            await Task.Delay(150);
            await backend.SubmitAsync(new AgentRunRequest("pg-notify-test", "{}"));

            var notified = await waitTask;
            Assert.That(notified, Is.True);
        }
    }

    [Test]
    [Category("Docker")]
    public async Task PostgresAgentRunBackend_ClaimAsync_prevents_double_claims_under_concurrent_workers()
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
            var typeInfo = (JsonTypeInfo<AgentRunRecord>)JsonOptions.GetTypeInfo(typeof(AgentRunRecord));
            await using var backend = new PostgresAgentRunBackend(container.GetConnectionString(), typeInfo);
            await backend.EnsureSchemaAsync();

            for (var i = 0; i < 5; i++)
                await backend.SubmitAsync(new AgentRunRequest("pg-concurrent", $"{{\"i\":{i}}}"));

            var claims = await Task.WhenAll(
                Enumerable.Range(0, 5).Select(i => backend.ClaimAsync($"worker-{i}", TimeSpan.FromMinutes(1)).AsTask()));

            var claimedIds = claims.Where(c => c is not null).Select(c => c!.RunId).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(claimedIds, Has.Count.EqualTo(5));
                Assert.That(claimedIds.Distinct().Count(), Is.EqualTo(5));
            });
        }
    }

    [Test]
    [Category("Docker")]
    public async Task PostgresAgentRunBackend_rejects_stale_fencing_token_after_reclaim()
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
            var typeInfo = (JsonTypeInfo<AgentRunRecord>)JsonOptions.GetTypeInfo(typeof(AgentRunRecord));
            await using var backend = new PostgresAgentRunBackend(container.GetConnectionString(), typeInfo);
            await backend.EnsureSchemaAsync();

            await backend.SubmitAsync(new AgentRunRequest("pg-fence", "{}"));
            var staleLease = await backend.ClaimAsync("worker-1", TimeSpan.FromMilliseconds(1));
            Assert.That(staleLease, Is.Not.Null);

            await Task.Delay(30);
            var freshLease = await backend.ClaimAsync("worker-2", TimeSpan.FromMinutes(1));
            Assert.That(freshLease, Is.Not.Null);
            Assert.That(freshLease!.FencingToken, Is.GreaterThan(staleLease!.FencingToken));

            var staleComplete = await backend.CompleteAsync(staleLease, "{\"stale\":true}");
            Assert.That(staleComplete, Is.False);

            var freshComplete = await backend.CompleteAsync(freshLease, "{\"fresh\":true}");
            Assert.That(freshComplete, Is.True);
        }
    }

    [Test]
    [Category("Docker")]
    public async Task PostgresSessionApprovalMemory_persists_and_clears_grants_against_live_Postgres()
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
            var connStr = container.GetConnectionString();
            var req = new ToolApprovalRequest("a1", "pg-sess-1", "prescribe", "{\"dose\":\"500mg\"}", DateTimeOffset.UtcNow);

            await using (var store = new PostgresSessionApprovalMemory(connStr))
            {
                await store.EnsureSchemaAsync();
                await store.RecordDecisionAsync(
                    req,
                    ToolApprovalDecision.ApproveWithEdits("{\"dose\":\"250mg\"}", "dr-smith", scope: ApprovalScope.SessionCall));
            }

            await using var reopened = new PostgresSessionApprovalMemory(connStr);
            var granted = await reopened.TryGetGrantedDecisionAsync(req);
            Assert.That(granted, Is.Not.Null);
            Assert.That(granted!.ModifiedArgumentsJson, Is.EqualTo("{\"dose\":\"250mg\"}"));

            await reopened.ClearSessionAsync("pg-sess-1");
            Assert.That(await reopened.TryGetGrantedDecisionAsync(req), Is.Null);
        }
    }

    [Test]
    [Category("Docker")]
    public async Task PostgresAgentRunBackend_SubmitAsync_deduplicates_by_IdempotencyKey()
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
            var typeInfo = (JsonTypeInfo<AgentRunRecord>)JsonOptions.GetTypeInfo(typeof(AgentRunRecord));
            await using var backend = new PostgresAgentRunBackend(container.GetConnectionString(), typeInfo);
            await backend.EnsureSchemaAsync();

            var first = await backend.SubmitAsync(new AgentRunRequest("pg-idem", "{}", IdempotencyKey: "idem-key-1"));
            var second = await backend.SubmitAsync(new AgentRunRequest("pg-idem", "{}", IdempotencyKey: "idem-key-1"));

            Assert.That(second.RunId, Is.EqualTo(first.RunId));
        }
    }

    [Test]
    [Category("Docker")]
    public async Task PostgresAgentRunBackend_ExpireWaitingRunsAsync_transitions_expired_runs_in_Postgres()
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
            var typeInfo = (JsonTypeInfo<AgentRunRecord>)JsonOptions.GetTypeInfo(typeof(AgentRunRecord));
            await using var backend = new PostgresAgentRunBackend(container.GetConnectionString(), typeInfo);
            await backend.EnsureSchemaAsync();

            var now = DateTimeOffset.UtcNow;
            var sub = await backend.SubmitAsync(new AgentRunRequest("pg-expire", "{}", Deadline: now.AddMinutes(5)));
            var lease = await backend.ClaimAsync("worker-1", TimeSpan.FromMinutes(1));
            Assert.That(lease, Is.Not.Null);

            await backend.WaitForInputAsync(lease!, "{}", "Needs review");

            var expiredCount = await backend.ExpireWaitingRunsAsync(now.AddMinutes(10));
            var record = await backend.GetAsync(sub.RunId);

            Assert.Multiple(() =>
            {
                Assert.That(expiredCount, Is.EqualTo(1));
                Assert.That(record, Is.Not.Null);
                Assert.That(record!.Status, Is.EqualTo(AgentRunStatus.DeadlineExceeded));
            });
        }
    }

    [Test]
    [Category("Docker")]
    public async Task PostgresModelRateLimiter_enforces_shared_RPM_across_multiple_instances()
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
            var connStr = container.GetConnectionString();
            await using var node1 = new PostgresModelRateLimiter(connStr, requestsPerMinute: 2);
            await using var node2 = new PostgresModelRateLimiter(connStr, requestsPerMinute: 2);
            await node1.EnsureSchemaAsync();

            await (await node1.AcquireAsync("gpt-4o")).DisposeAsync();
            await (await node2.AcquireAsync("gpt-4o")).DisposeAsync();

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            Assert.CatchAsync<OperationCanceledException>(async () =>
                await node1.AcquireAsync("gpt-4o", cancellationToken: cts.Token));
        }
    }
}
