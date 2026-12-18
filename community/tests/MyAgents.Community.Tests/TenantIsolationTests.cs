using MyAgents.Core.Execution;
using MyAgents.Core.Memory;
using MyAgents.Core.Security;
using MyAgents.Memory;
using MyAgents.Runtime.Workers.Sqlite;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class TenantIsolationTests
{
    private string _tempDir = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"myagents-tenant-{Guid.NewGuid():N}");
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
    public void AgentTenantContext_rejects_empty_or_colon_containing_ids()
    {
        Assert.Throws<ArgumentException>(() => _ = new AgentTenantContext(""));
        Assert.Throws<ArgumentException>(() => _ = new AgentTenantContext("   "));
        Assert.Throws<ArgumentException>(() => _ = new AgentTenantContext("tenant:injected"));
        Assert.That(new AgentTenantContext("acme-corp").TenantId, Is.EqualTo("acme-corp"));
    }

    [Test]
    public async Task TenantScopedRunBackend_blocks_cross_tenant_read_cancel_and_resume()
    {
        var dbPath = Path.Combine(_tempDir, "runs.db");
        var shared = new SqliteAgentRunBackend(dbPath);
        var tenantA = new TenantScopedRunBackend(shared, "tenant-a");
        var tenantB = new TenantScopedRunBackend(shared, "tenant-b");

        var submission = await tenantA.SubmitAsync(new AgentRunRequest("h1", "{}"));

        Assert.Multiple(async () =>
        {
            Assert.That(await tenantA.GetAsync(submission.RunId), Is.Not.Null);
            Assert.That(await tenantB.GetAsync(submission.RunId), Is.Null, "Cross-tenant GetAsync must fail closed.");
            Assert.That(await tenantB.CancelAsync(submission.RunId), Is.False, "Cross-tenant CancelAsync must fail closed.");
            Assert.That(await tenantB.ResumeAsync(submission.RunId, "{}"), Is.False, "Cross-tenant ResumeAsync must fail closed.");
        });

        // Verify Tenant A's run was not cancelled by Tenant B
        var recordA = await tenantA.GetAsync(submission.RunId);
        Assert.That(recordA?.Status, Is.EqualTo(AgentRunStatus.Queued));

        // Mismatched explicit ScopeKey on SubmitAsync must throw UnauthorizedAccessException
        Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await tenantB.SubmitAsync(new AgentRunRequest("h1", "{}", ScopeKey: "tenant-a")));
    }

    [Test]
    public async Task TenantScopedScheduleStore_isolates_schedules_between_tenants()
    {
        var dbPath = Path.Combine(_tempDir, "schedules.db");
        var shared = new SqliteAgentScheduleStore(dbPath);
        var tenantA = new TenantScopedScheduleStore(shared, "tenant-a");
        var tenantB = new TenantScopedScheduleStore(shared, "tenant-b");

        await tenantA.UpsertAsync(new AgentScheduleDefinition("sched-a", "0 * * * *", "h1", "{}"));
        await tenantB.UpsertAsync(new AgentScheduleDefinition("sched-b", "0 * * * *", "h1", "{}"));

        var listA = await tenantA.ListAsync();
        var listB = await tenantB.ListAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(listA.Select(s => s.Definition.ScheduleId), Is.EqualTo(new[] { "sched-a" }));
            Assert.That(listB.Select(s => s.Definition.ScheduleId), Is.EqualTo(new[] { "sched-b" }));
            Assert.That(await tenantB.GetAsync("sched-a"), Is.Null);
            Assert.That(await tenantB.PauseAsync("sched-a"), Is.False);
            Assert.That(await tenantB.RemoveAsync("sched-a"), Is.False);
        });

        Assert.That(await tenantA.GetAsync("sched-a"), Is.Not.Null, "Tenant A's schedule must remain intact.");
    }

    [Test]
    public async Task TenantScopedMemoryStore_isolates_identical_namespaces_and_keys()
    {
        var shared = new InMemoryMemoryStore();
        var tenantA = new TenantScopedMemoryStore(shared, "tenant-a");
        var tenantB = new TenantScopedMemoryStore(shared, "tenant-b");

        await tenantA.SetAsync(new MemoryEntry("theme", "prefs", "dark"));
        await tenantB.SetAsync(new MemoryEntry("theme", "prefs", "light"));

        var entryA = await tenantA.GetAsync("prefs", "theme");
        var entryB = await tenantB.GetAsync("prefs", "theme");

        Assert.Multiple(() =>
        {
            Assert.That(entryA?.Content, Is.EqualTo("dark"));
            Assert.That(entryA?.Namespace, Is.EqualTo("prefs"));
            Assert.That(entryB?.Content, Is.EqualTo("light"));
            Assert.That(entryB?.Namespace, Is.EqualTo("prefs"));
        });

        await tenantB.ClearAsync("prefs");
        Assert.Multiple(async () =>
        {
            Assert.That(await tenantB.GetAsync("prefs", "theme"), Is.Null);
            Assert.That((await tenantA.GetAsync("prefs", "theme"))?.Content, Is.EqualTo("dark"));
        });
    }

    [Test]
    public async Task TenantScopedMemoryStore_rejects_blank_or_null_namespace()
    {
        var inner = new InMemoryMemoryStore();
        var tenant = new TenantScopedMemoryStore(inner, "tenant-a");

        Assert.ThrowsAsync<ArgumentException>(async () =>
            await tenant.SetAsync(new MemoryEntry("k", " ", "x")));
        Assert.ThrowsAsync<ArgumentException>(async () =>
            await tenant.GetAsync(" ", "k"));
        Assert.ThrowsAsync<ArgumentException>(async () =>
            await tenant.SearchAsync(" "));
        Assert.ThrowsAsync<ArgumentException>(async () =>
            await tenant.DeleteAsync(" ", "k"));
        Assert.ThrowsAsync<ArgumentException>(async () =>
            await tenant.ClearAsync(" "));

        Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await tenant.SetAsync(new MemoryEntry("k", null!, "x")));
        Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await tenant.GetAsync(null!, "k"));

        // Nothing may have been stored under the fabricated tenant:...: namespaces.
        Assert.Multiple(async () =>
        {
            Assert.That(await inner.GetAsync("tenant:tenant-a: ", "k"), Is.Null);
            Assert.That(await inner.GetAsync("tenant:tenant-a:", "k"), Is.Null);
        });
    }

    [Test]
    public async Task TenantScopedMemoryStore_rejects_blank_or_null_key()
    {
        var inner = new InMemoryMemoryStore();
        var tenant = new TenantScopedMemoryStore(inner, "tenant-a");

        Assert.ThrowsAsync<ArgumentException>(async () =>
            await tenant.SetAsync(new MemoryEntry(" ", "prefs", "x")));
        Assert.ThrowsAsync<ArgumentException>(async () =>
            await tenant.GetAsync("prefs", " "));
        Assert.ThrowsAsync<ArgumentException>(async () =>
            await tenant.DeleteAsync("prefs", " "));

        Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await tenant.SetAsync(new MemoryEntry(null!, "prefs", "x")));
        Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await tenant.GetAsync("prefs", null!));
        Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await tenant.DeleteAsync("prefs", null!));
    }

    [Test]
    public async Task Per_scope_lease_limit_prevents_noisy_neighbor_from_starving_other_tenant()
    {
        var dbPath = Path.Combine(_tempDir, "fair.db");
        var backend = new SqliteAgentRunBackend(
            dbPath,
            timeProvider: null,
            options: new AgentRunBackendOptions { MaxLeasedRunsPerScope = 2 });

        var tenantA = new TenantScopedRunBackend(backend, "tenant-a");
        var tenantB = new TenantScopedRunBackend(backend, "tenant-b");

        for (var i = 0; i < 5; i++)
            await tenantA.SubmitAsync(new AgentRunRequest("h1", $"{{\"i\":{i}}}"));
        await tenantB.SubmitAsync(new AgentRunRequest("h1", "{\"quiet\":true}"));

        var l1 = await backend.ClaimAsync("w1", TimeSpan.FromMinutes(1));
        var l2 = await backend.ClaimAsync("w2", TimeSpan.FromMinutes(1));
        var l3 = await backend.ClaimAsync("w3", TimeSpan.FromMinutes(1));

        Assert.Multiple(() =>
        {
            Assert.That(l1?.Request.ScopeKey, Is.EqualTo("tenant-a"));
            Assert.That(l2?.Request.ScopeKey, Is.EqualTo("tenant-a"));
            Assert.That(l3?.Request.ScopeKey, Is.EqualTo("tenant-b"),
                "Tenant B must be claimed once Tenant A hits MaxLeasedRunsPerScope.");
        });
    }
    /// <summary>B5/D1: a tenant-scoped backend can only see and cancel its own batches.</summary>
    [Test]
    public async Task Tenant_backend_batches_are_scoped_to_its_tenant()
    {
        var inner = new InMemoryAgentRunBackend();
        var tenantA = new TenantScopedRunBackend(inner, "tenant-a");
        var tenantB = new TenantScopedRunBackend(inner, "tenant-b");

        var runA = await tenantA.SubmitAsync(new AgentRunRequest("h", "{}", BatchId: "batch-1"));
        var runB = await tenantB.SubmitAsync(new AgentRunRequest("h", "{}", BatchId: "batch-1"));

        var catalogB = (IAgentRunBatchCatalog)tenantB;
        var controllerA = (IAgentRunBatchController)tenantA;

        var visibleToB = await catalogB.GetBatchRunsAsync("batch-1");
        Assert.That(visibleToB.Select(record => record.RunId), Is.EqualTo(new[] { runB.RunId }),
            "Tenant b's batch view must contain only its own run.");
        Assert.That(await controllerA.CancelBatchAsync("batch-1"), Is.EqualTo(1));
        Assert.That((await inner.GetAsync(runB.RunId))!.Status, Is.EqualTo(AgentRunStatus.Queued),
            "Tenant a's batch cancel must not reach tenant b's run.");

        Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await catalogB.GetBatchRunsAsync("batch-1", "tenant-a"));
        Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await controllerA.CancelBatchAsync("batch-1", "tenant-b"));
        Assert.That(runA.RunId, Is.Not.EqualTo(runB.RunId));
    }

}
