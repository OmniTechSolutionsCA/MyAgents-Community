using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers.Sqlite;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class ScopedWorkerClaimingTests
{
    private string _tempDir = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"myagents-claim-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task Filtered_ClaimAsync_routes_runs_to_matching_handler_workers()
    {
        var dbPath = Path.Combine(_tempDir, "handlers.db");
        var backend = new SqliteAgentRunBackend(dbPath);

        await backend.SubmitAsync(new AgentRunRequest("billing-agent", "{}"));
        await backend.SubmitAsync(new AgentRunRequest("gpu-vision-agent", "{}"));

        var gpuLease = await backend.ClaimAsync(
            "gpu-worker-1",
            TimeSpan.FromMinutes(1),
            new AgentRunClaimFilter(HandlerIds: ["gpu-vision-agent"]));
        var gpuSecond = await backend.ClaimAsync(
            "gpu-worker-1",
            TimeSpan.FromMinutes(1),
            new AgentRunClaimFilter(HandlerIds: ["gpu-vision-agent"]));
        var billingLease = await backend.ClaimAsync(
            "billing-worker-1",
            TimeSpan.FromMinutes(1),
            new AgentRunClaimFilter(HandlerIds: ["billing-agent"]));

        Assert.Multiple(() =>
        {
            Assert.That(gpuLease?.Request.HandlerId, Is.EqualTo("gpu-vision-agent"));
            Assert.That(gpuSecond, Is.Null, "GPU worker must not claim billing-agent runs.");
            Assert.That(billingLease?.Request.HandlerId, Is.EqualTo("billing-agent"));
        });
    }

    [Test]
    public async Task TenantScopedRunBackend_ClaimAsync_claims_only_its_own_tenant_runs()
    {
        var dbPath = Path.Combine(_tempDir, "tenant-claim.db");
        var shared = new SqliteAgentRunBackend(dbPath);
        var tenantA = new TenantScopedRunBackend(shared, "tenant-a");
        var tenantB = new TenantScopedRunBackend(shared, "tenant-b");

        await tenantA.SubmitAsync(new AgentRunRequest("h1", "{}"));
        await tenantB.SubmitAsync(new AgentRunRequest("h1", "{}"));

        var leaseB1 = await tenantB.ClaimAsync("worker-b", TimeSpan.FromMinutes(1));
        var leaseB2 = await tenantB.ClaimAsync("worker-b", TimeSpan.FromMinutes(1));
        var leaseA1 = await tenantA.ClaimAsync("worker-a", TimeSpan.FromMinutes(1));

        Assert.Multiple(() =>
        {
            Assert.That(leaseB1?.Request.ScopeKey, Is.EqualTo("tenant-b"));
            Assert.That(leaseB2, Is.Null, "Tenant B worker must not claim Tenant A runs.");
            Assert.That(leaseA1?.Request.ScopeKey, Is.EqualTo("tenant-a"));
        });
    }

    [Test]
    public async Task Combined_HandlerIds_and_ScopeKey_filter_composes_both_predicates()
    {
        var dbPath = Path.Combine(_tempDir, "combined.db");
        var backend = new SqliteAgentRunBackend(dbPath);

        await backend.SubmitAsync(new AgentRunRequest("h1", "{}", ScopeKey: "tenant-a"));
        await backend.SubmitAsync(new AgentRunRequest("h2", "{}", ScopeKey: "tenant-a"));
        await backend.SubmitAsync(new AgentRunRequest("h2", "{}", ScopeKey: "tenant-b"));

        var match = await backend.ClaimAsync(
            "worker-1",
            TimeSpan.FromMinutes(1),
            new AgentRunClaimFilter(HandlerIds: ["h2"], ScopeKey: "tenant-b"));
        var none = await backend.ClaimAsync(
            "worker-1",
            TimeSpan.FromMinutes(1),
            new AgentRunClaimFilter(HandlerIds: ["h2"], ScopeKey: "tenant-b"));

        Assert.Multiple(() =>
        {
            Assert.That(match?.Request.HandlerId, Is.EqualTo("h2"));
            Assert.That(match?.Request.ScopeKey, Is.EqualTo("tenant-b"));
            Assert.That(none, Is.Null);
        });
    }
}
