using Microsoft.Extensions.AI;
using MyAgents.Core.Execution;
using MyAgents.Core.Memory;
using MyAgents.Core.Security;
using MyAgents.Memory;
using MyAgents.Memory.Sqlite;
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
    public async Task TenantScopedScheduleStore_rejects_cross_tenant_upsert_with_same_id()
    {
        var dbPath = Path.Combine(_tempDir, "schedules-overwrite.db");
        var shared = new SqliteAgentScheduleStore(dbPath);
        var tenantA = new TenantScopedScheduleStore(shared, "tenant-a");
        var tenantB = new TenantScopedScheduleStore(shared, "tenant-b");

        await tenantA.UpsertAsync(new AgentScheduleDefinition(
            "daily",
            "0 9 * * *",
            "a-handler",
            "{\"owner\":\"a\"}"));

        Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await tenantB.UpsertAsync(new AgentScheduleDefinition(
                "daily",
                "* * * * *",
                "b-handler",
                "{\"owner\":\"b\"}")));
        Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await tenantB.UpsertAsync(new AgentScheduleDefinition(
                "daily",
                "* * * * *",
                "b-handler",
                "{\"owner\":\"b\"}",
                ScopeKey: "tenant-a")));

        var storedA = await tenantA.GetAsync("daily");
        var storedB = await tenantB.GetAsync("daily");
        var raw = await shared.GetAsync("daily");

        Assert.Multiple(() =>
        {
            Assert.That(storedA?.Definition.ScopeKey, Is.EqualTo("tenant-a"));
            Assert.That(storedA?.Definition.CronExpression, Is.EqualTo("0 9 * * *"));
            Assert.That(storedA?.Definition.HandlerId, Is.EqualTo("a-handler"));
            Assert.That(storedA?.Definition.InputJson, Is.EqualTo("{\"owner\":\"a\"}"));
            Assert.That(raw?.Definition.ScopeKey, Is.EqualTo("tenant-a"));
            Assert.That(raw?.Definition.HandlerId, Is.EqualTo("a-handler"));
            Assert.That(storedB, Is.Null);
        });
    }

    [Test]
    public async Task TenantScopedScheduleStore_allows_same_tenant_update()
    {
        var dbPath = Path.Combine(_tempDir, "schedules-update.db");
        var shared = new SqliteAgentScheduleStore(dbPath);
        var tenantA = new TenantScopedScheduleStore(shared, "tenant-a");

        var created = await tenantA.UpsertAsync(new AgentScheduleDefinition(
            "daily",
            "0 9 * * *",
            "a-handler",
            "{\"v\":1}"));
        var updated = await tenantA.UpsertAsync(new AgentScheduleDefinition(
            "daily",
            "0 10 * * *",
            "a-handler-2",
            "{\"v\":2}"));

        Assert.Multiple(() =>
        {
            Assert.That(updated.Definition.ScopeKey, Is.EqualTo("tenant-a"));
            Assert.That(updated.Definition.CronExpression, Is.EqualTo("0 10 * * *"));
            Assert.That(updated.Definition.HandlerId, Is.EqualTo("a-handler-2"));
            Assert.That(updated.Definition.InputJson, Is.EqualTo("{\"v\":2}"));
            Assert.That(updated.CreatedAtUtc, Is.EqualTo(created.CreatedAtUtc));
        });
    }

    [Test]
    public async Task TenantScopedScheduleStore_rejects_claiming_unscoped_schedule()
    {
        var dbPath = Path.Combine(_tempDir, "schedules-unscoped.db");
        var shared = new SqliteAgentScheduleStore(dbPath);
        var tenantA = new TenantScopedScheduleStore(shared, "tenant-a");

        await shared.UpsertAsync(new AgentScheduleDefinition(
            "legacy",
            "0 * * * *",
            "legacy-handler",
            "{}",
            ScopeKey: null));

        Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await tenantA.UpsertAsync(new AgentScheduleDefinition(
                "legacy",
                "* * * * *",
                "tenant-handler",
                "{}")));

        var raw = await shared.GetAsync("legacy");
        Assert.Multiple(() =>
        {
            Assert.That(raw?.Definition.ScopeKey, Is.Null);
            Assert.That(raw?.Definition.HandlerId, Is.EqualTo("legacy-handler"));
            Assert.That(raw?.Definition.CronExpression, Is.EqualTo("0 * * * *"));
        });
    }

    [Test]
    public async Task TenantScopedScheduleStore_blocks_overwrite_even_when_inner_store_is_permissive()
    {
        var shared = new PermissiveScheduleStore();
        var tenantA = new TenantScopedScheduleStore(shared, "tenant-a");
        var tenantB = new TenantScopedScheduleStore(shared, "tenant-b");

        await tenantA.UpsertAsync(new AgentScheduleDefinition(
            "daily",
            "0 9 * * *",
            "a-handler",
            "{\"owner\":\"a\"}"));

        Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await tenantB.UpsertAsync(new AgentScheduleDefinition(
                "daily",
                "* * * * *",
                "b-handler",
                "{\"owner\":\"b\"}")));

        var raw = await shared.GetAsync("daily");
        Assert.Multiple(() =>
        {
            Assert.That(raw?.Definition.ScopeKey, Is.EqualTo("tenant-a"));
            Assert.That(raw?.Definition.HandlerId, Is.EqualTo("a-handler"));
        });
    }

    [Test]
    public async Task TenantScopedScheduleStore_compares_scope_keys_case_sensitively()
    {
        var shared = new PermissiveScheduleStore();
        var upper = new TenantScopedScheduleStore(shared, "Acme");
        var lower = new TenantScopedScheduleStore(shared, "acme");

        await upper.UpsertAsync(new AgentScheduleDefinition(
            "daily",
            "0 9 * * *",
            "upper-handler",
            "{}"));

        Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await lower.UpsertAsync(new AgentScheduleDefinition(
                "daily",
                "* * * * *",
                "lower-handler",
                "{}")));

        var raw = await shared.GetAsync("daily");
        Assert.Multiple(() =>
        {
            Assert.That(raw?.Definition.ScopeKey, Is.EqualTo("Acme"));
            Assert.That(raw?.Definition.HandlerId, Is.EqualTo("upper-handler"));
        });
    }

    [Test]
    public async Task TenantScopedScheduleStore_concurrent_cross_tenant_upserts_allow_only_one_owner()
    {
        var dbPath = Path.Combine(_tempDir, "schedules-concurrent.db");
        var shared = new SqliteAgentScheduleStore(dbPath);
        var tenantA = new TenantScopedScheduleStore(shared, "tenant-a");
        var tenantB = new TenantScopedScheduleStore(shared, "tenant-b");

        for (var i = 0; i < 5; i++)
        {
            var scheduleId = $"daily-{i}";
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<(bool Success, string TenantId, string HandlerId)> TryUpsert(
                TenantScopedScheduleStore tenant,
                string tenantId,
                string handlerId)
            {
                await start.Task;
                try
                {
                    await tenant.UpsertAsync(new AgentScheduleDefinition(
                        scheduleId,
                        "0 9 * * *",
                        handlerId,
                        $"{{\"owner\":\"{tenantId}\"}}"));
                    return (true, tenantId, handlerId);
                }
                catch (UnauthorizedAccessException)
                {
                    return (false, tenantId, handlerId);
                }
            }

            var taskA = TryUpsert(tenantA, "tenant-a", "a-handler");
            var taskB = TryUpsert(tenantB, "tenant-b", "b-handler");
            start.SetResult();
            var results = await Task.WhenAll(taskA, taskB);

            var winner = results.Single(r => r.Success);
            var raw = await shared.GetAsync(scheduleId);
            Assert.Multiple(() =>
            {
                Assert.That(results.Count(r => r.Success), Is.EqualTo(1));
                Assert.That(raw?.Definition.ScopeKey, Is.EqualTo(winner.TenantId));
                Assert.That(raw?.Definition.HandlerId, Is.EqualTo(winner.HandlerId));
            });
        }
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
    public async Task TenantScopedMemoryStore_isolates_case_variant_tenants_on_VectorMemoryStore()
    {
        var shared = new VectorMemoryStore(new StubEmbeddingGenerator());
        await AssertCaseVariantIsolationAsync(shared);
    }

    [Test]
    public async Task TenantScopedMemoryStore_isolates_case_variant_tenants_on_SqliteMemoryStore()
    {
        var dbPath = Path.Combine(_tempDir, "memory-case-isolation.db");
        using var shared = new SqliteMemoryStore(dbPath, new StubEmbeddingGenerator());
        await AssertCaseVariantIsolationAsync(shared);
    }

    [Test]
    public void TenantScopedMemoryStore_rejects_empty_or_whitespace_namespace()
    {
        var store = new TenantScopedMemoryStore(new InMemoryMemoryStore(), "acme");

        Assert.Multiple(() =>
        {
            Assert.ThrowsAsync<ArgumentException>(async () => await store.GetAsync("", "k"));
            Assert.ThrowsAsync<ArgumentException>(async () => await store.GetAsync("   ", "k"));
            Assert.ThrowsAsync<ArgumentException>(async () => await store.SetAsync(new MemoryEntry("k", "   ", "v")));
            Assert.ThrowsAsync<ArgumentException>(async () => await store.SearchAsync("", "q"));
            Assert.ThrowsAsync<ArgumentException>(async () => await store.DeleteAsync(" ", "k"));
            Assert.ThrowsAsync<ArgumentException>(async () => await store.ClearAsync(""));
        });
    }

    private static async Task AssertCaseVariantIsolationAsync(IMemoryStore shared)
    {
        var upper = new TenantScopedMemoryStore(shared, "Acme");
        var lower = new TenantScopedMemoryStore(shared, "acme");

        await upper.SetAsync(new MemoryEntry("secret", "notes", "Acme's secret"));
        await lower.SetAsync(new MemoryEntry("other", "notes", "acme's note"));

        Assert.Multiple(async () =>
        {
            Assert.That(await lower.GetAsync("notes", "secret"), Is.Null);
            Assert.That(await upper.GetAsync("notes", "other"), Is.Null);
            Assert.That((await upper.GetAsync("notes", "secret"))?.Content, Is.EqualTo("Acme's secret"));
            Assert.That((await upper.GetAsync("notes", "secret"))?.Namespace, Is.EqualTo("notes"));
            Assert.That((await lower.GetAsync("notes", "other"))?.Content, Is.EqualTo("acme's note"));
        });

        var lowerSearch = await lower.SearchAsync("notes", "secret");
        Assert.That(lowerSearch.Any(e => e.Key == "secret"), Is.False);

        var lowerAll = await lower.SearchAsync("notes", query: null);
        Assert.That(lowerAll.Select(e => e.Key), Is.EqualTo(new[] { "other" }));
        Assert.That(lowerAll.All(e => e.Namespace == "notes"), Is.True);

        await lower.DeleteAsync("notes", "secret");
        Assert.That((await upper.GetAsync("notes", "secret"))?.Content, Is.EqualTo("Acme's secret"));

        await lower.ClearAsync("notes");
        Assert.Multiple(async () =>
        {
            Assert.That(await lower.GetAsync("notes", "other"), Is.Null);
            Assert.That((await upper.GetAsync("notes", "secret"))?.Content, Is.EqualTo("Acme's secret"));
        });
    }

    [Test]
    public async Task TenantScopedMemoryStore_forwards_and_isolates_change_notifications()
    {
        var shared = new InMemoryMemoryStore();
        var upper = new TenantScopedMemoryStore(shared, "Acme");
        var lower = new TenantScopedMemoryStore(shared, "acme");

        var upperEvents = new List<MemoryStoreChangedEvent>();
        var lowerEvents = new List<MemoryStoreChangedEvent>();

        using var upperSub = upper.Subscribe(upperEvents.Add);
        using var lowerSub = lower.Subscribe(lowerEvents.Add);

        await upper.SetAsync(new MemoryEntry("k1", "notes", "Acme value"));
        await lower.SetAsync(new MemoryEntry("k2", "notes", "acme value"));
        await shared.SetAsync(new MemoryEntry("k3", "notes", "unscoped value"));
        await lower.DeleteAsync("notes", "k2");
        await upper.ClearAsync("notes");

        Assert.Multiple(() =>
        {
            Assert.That(upperEvents, Has.Count.EqualTo(2));
            Assert.That(upperEvents[0].Kind, Is.EqualTo(MemoryStoreChangeKind.Set));
            Assert.That(upperEvents[0].Namespace, Is.EqualTo("notes"));
            Assert.That(upperEvents[0].Key, Is.EqualTo("k1"));
            Assert.That(upperEvents[0].Entry?.Namespace, Is.EqualTo("notes"));
            Assert.That(upperEvents[1].Kind, Is.EqualTo(MemoryStoreChangeKind.Clear));
            Assert.That(upperEvents[1].Namespace, Is.EqualTo("notes"));

            Assert.That(lowerEvents, Has.Count.EqualTo(2));
            Assert.That(lowerEvents[0].Kind, Is.EqualTo(MemoryStoreChangeKind.Set));
            Assert.That(lowerEvents[0].Namespace, Is.EqualTo("notes"));
            Assert.That(lowerEvents[0].Key, Is.EqualTo("k2"));
            Assert.That(lowerEvents[0].Entry?.Namespace, Is.EqualTo("notes"));
            Assert.That(lowerEvents[1].Kind, Is.EqualTo(MemoryStoreChangeKind.Delete));
            Assert.That(lowerEvents[1].Namespace, Is.EqualTo("notes"));
            Assert.That(lowerEvents[1].Key, Is.EqualTo("k2"));
        });
    }

    [Test]
    public void TenantScopedMemoryStore_subscribe_returns_noop_when_inner_does_not_notify()
    {
        var inner = new NonNotifyingMemoryStore();
        var scoped = new TenantScopedMemoryStore(inner, "acme");

        using var sub = scoped.Subscribe(_ => { });
        Assert.DoesNotThrow(() => sub.Dispose());
    }

    [Test]
    public async Task SqliteMemoryStore_MigrateLegacyTenantNamespacesAsync_migrates_exact_case_and_preserves_conflicts()
    {
        var dbPath = Path.Combine(_tempDir, "legacy-migration.db");
        using (var store = new SqliteMemoryStore(dbPath, new StubEmbeddingGenerator()))
        {
            // Seed legacy rows directly using the pre-fix format, including a case-variant sibling and a target conflict.
            await store.SetAsync(new MemoryEntry("k1", "tenant:acme:notes", "legacy acme"));
            await store.SetAsync(new MemoryEntry("k2", "tenant:acme:notes", "legacy acme overwritten check"));
            await store.SetAsync(new MemoryEntry("k3", "tenant:Acme:notes", "legacy Acme"));

            var scopedLower = new TenantScopedMemoryStore(store, "acme");
            await scopedLower.SetAsync(new MemoryEntry("k2", "notes", "newer hex acme"));

            var migratedLower = await store.MigrateLegacyTenantNamespacesAsync("acme");
            Assert.That(migratedLower, Is.EqualTo(1));

            // Second run is idempotent.
            Assert.That(await store.MigrateLegacyTenantNamespacesAsync("acme"), Is.EqualTo(0));

            Assert.Multiple(async () =>
            {
                Assert.That((await scopedLower.GetAsync("notes", "k1"))?.Content, Is.EqualTo("legacy acme"));
                Assert.That((await scopedLower.GetAsync("notes", "k2"))?.Content, Is.EqualTo("newer hex acme"));
                Assert.That(await scopedLower.GetAsync("notes", "k3"), Is.Null);
            });

            // Legacy Acme row was untouched when migrating "acme", and can now be migrated independently.
            var migratedUpper = await store.MigrateLegacyTenantNamespacesAsync("Acme");
            Assert.That(migratedUpper, Is.EqualTo(1));

            var scopedUpper = new TenantScopedMemoryStore(store, "Acme");
            Assert.That((await scopedUpper.GetAsync("notes", "k3"))?.Content, Is.EqualTo("legacy Acme"));
            Assert.That(await scopedLower.GetAsync("notes", "k3"), Is.Null);
        }

        // Verify persistence after reopening the SQLite database.
        using (var reopened = new SqliteMemoryStore(dbPath, new StubEmbeddingGenerator()))
        {
            var scopedLower = new TenantScopedMemoryStore(reopened, "acme");
            var scopedUpper = new TenantScopedMemoryStore(reopened, "Acme");

            Assert.Multiple(async () =>
            {
                Assert.That((await scopedLower.GetAsync("notes", "k1"))?.Content, Is.EqualTo("legacy acme"));
                Assert.That((await scopedLower.GetAsync("notes", "k2"))?.Content, Is.EqualTo("newer hex acme"));
                Assert.That((await scopedUpper.GetAsync("notes", "k3"))?.Content, Is.EqualTo("legacy Acme"));
            });
        }
    }

    [Test]
    public async Task TenantScopedMemoryStore_keeps_HybridMemoryRetriever_synchronized_without_cross_tenant_leakage()
    {
        var shared = new InMemoryMemoryStore();
        var upper = new TenantScopedMemoryStore(shared, "Acme");
        var lower = new TenantScopedMemoryStore(shared, "acme");
        using var lowerRetriever = new HybridMemoryRetriever(lower);

        // Hydrate the BM25 index first so subsequent updates depend on IMemoryStoreChangeNotifier.
        var initial = await lowerRetriever.SearchHybridAsync("notes", new HybridMemoryQuery("seed"));
        Assert.That(initial, Is.Empty);

        await upper.SetAsync(new MemoryEntry("u1", "notes", "classified falcon protocol"));
        await lower.SetAsync(new MemoryEntry("l1", "notes", "public sparrow checklist"));

        var leaked = await lowerRetriever.SearchHybridAsync("notes", new HybridMemoryQuery("falcon"));
        var ownSet = await lowerRetriever.SearchHybridAsync("notes", new HybridMemoryQuery("sparrow"));
        Assert.Multiple(() =>
        {
            Assert.That(leaked, Is.Empty);
            Assert.That(ownSet.Select(r => r.Entry.Key), Is.EqualTo(new[] { "l1" }));
            Assert.That(ownSet[0].Entry.Namespace, Is.EqualTo("notes"));
        });

        await lower.DeleteAsync("notes", "l1");
        var afterDelete = await lowerRetriever.SearchHybridAsync("notes", new HybridMemoryQuery("sparrow"));
        Assert.That(afterDelete, Is.Empty);

        await lower.SetAsync(new MemoryEntry("l2", "notes", "another sparrow item"));
        Assert.That(
            (await lowerRetriever.SearchHybridAsync("notes", new HybridMemoryQuery("sparrow"))).Select(r => r.Entry.Key),
            Is.EqualTo(new[] { "l2" }));

        await lower.ClearAsync("notes");
        Assert.That(await lowerRetriever.SearchHybridAsync("notes", new HybridMemoryQuery("sparrow")), Is.Empty);
    }

    [Test]
    public async Task SqliteMemoryStore_MigrateLegacyTenantNamespacesAsync_preserves_embeddings_and_enforces_prefix_and_disposal_guards()
    {
        var dbPath = Path.Combine(_tempDir, "legacy-guards.db");
        var store = new SqliteMemoryStore(dbPath, new StubEmbeddingGenerator());
        try
        {
            await store.SetAsync(new MemoryEntry("k1", "tenant:acme:notes", "alpha vector payload"));
            await store.SetAsync(new MemoryEntry("k2", "tenant:acme2:notes", "other tenant prefix"));

            var migrated = await store.MigrateLegacyTenantNamespacesAsync("acme");
            Assert.That(migrated, Is.EqualTo(1));

            var scopedAcme = new TenantScopedMemoryStore(store, "acme");
            Assert.Multiple(async () =>
            {
                Assert.That((await scopedAcme.GetAsync("notes", "k1"))?.Content, Is.EqualTo("alpha vector payload"));
                Assert.That(await scopedAcme.GetAsync("notes", "k2"), Is.Null);
                Assert.That((await store.GetAsync("tenant:acme2:notes", "k2"))?.Content, Is.EqualTo("other tenant prefix"));
            });

            var vectorHits = await store.VectorSearchAsync("tenant:61636d65:notes", "alpha vector payload", maxResults: 5);
            Assert.That(vectorHits.Select(h => h.Entry.Key), Is.EqualTo(new[] { "k1" }));

            Assert.Multiple(() =>
            {
                Assert.ThrowsAsync<ArgumentException>(async () => await store.MigrateLegacyTenantNamespacesAsync(""));
                Assert.ThrowsAsync<ArgumentException>(async () => await store.MigrateLegacyTenantNamespacesAsync("   "));
                Assert.ThrowsAsync<ArgumentException>(async () => await store.MigrateLegacyTenantNamespacesAsync("tenant:bad"));
            });
        }
        finally
        {
            store.Dispose();
        }

        Assert.ThrowsAsync<ObjectDisposedException>(async () => await store.MigrateLegacyTenantNamespacesAsync("acme"));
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

    private sealed class PermissiveScheduleStore : IAgentScheduleStore
    {
        private readonly Dictionary<string, AgentScheduleRecord> _records = new(StringComparer.Ordinal);

        public ValueTask<AgentScheduleRecord> UpsertAsync(
            AgentScheduleDefinition definition,
            CancellationToken cancellationToken = default)
        {
            var existing = _records.GetValueOrDefault(definition.ScheduleId);
            var now = DateTimeOffset.UnixEpoch;
            var record = new AgentScheduleRecord(
                definition,
                existing?.Status ?? AgentScheduleStatus.Active,
                existing?.NextRunAtUtc ?? now,
                existing?.LastTriggeredAtUtc,
                existing?.CreatedAtUtc ?? now,
                now);
            _records[definition.ScheduleId] = record;
            return ValueTask.FromResult(record);
        }

        public ValueTask<AgentScheduleRecord?> GetAsync(
            string scheduleId,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_records.GetValueOrDefault(scheduleId));

        public ValueTask<IReadOnlyList<AgentScheduleRecord>> ListAsync(
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentScheduleRecord>>(_records.Values.ToArray());

        public ValueTask<bool> PauseAsync(string scheduleId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);

        public ValueTask<bool> ResumeAsync(string scheduleId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);

        public ValueTask<bool> RemoveAsync(string scheduleId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);

        public ValueTask<IReadOnlyList<AgentScheduleRecord>> ListDueAsync(
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentScheduleRecord>>(Array.Empty<AgentScheduleRecord>());

        public ValueTask<bool> TryAdvanceAsync(
            string scheduleId,
            DateTimeOffset expectedNextRunAtUtc,
            DateTimeOffset newNextRunAtUtc,
            DateTimeOffset lastTriggeredAtUtc,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);
    }

    private sealed class StubEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var embeddings = values.Select(_ => new Embedding<float>(new float[] { 1f, 0f, 0f, 0f })).ToList();
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(embeddings));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class NonNotifyingMemoryStore : IMemoryStore
    {
        public ValueTask<MemoryEntry?> GetAsync(string ns, string key, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MemoryEntry?>(null);

        public ValueTask SetAsync(MemoryEntry entry, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask DeleteAsync(string ns, string key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask<IReadOnlyList<MemoryEntry>> SearchAsync(
            string ns,
            string? query = null,
            int maxResults = 10,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<MemoryEntry>>(Array.Empty<MemoryEntry>());

        public ValueTask ClearAsync(string ns, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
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

        // Nothing may have been stored under a fabricated tenant-prefixed namespace.
        Assert.Multiple(async () =>
        {
            var prefix = $"tenant:{Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes("tenant-a"))}:";
            Assert.That(await inner.GetAsync(prefix + " ", "k"), Is.Null);
            Assert.That(await inner.GetAsync(prefix, "k"), Is.Null);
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

}
