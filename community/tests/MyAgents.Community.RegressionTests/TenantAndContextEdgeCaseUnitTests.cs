using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Memory;
using MyAgents.Core.Security;
using MyAgents.Memory;
using MyAgents.Memory.Sqlite;
using MyAgents.Runtime.Workers.Sqlite;
using MyAgents.Testing;

namespace MyAgents.Tests;

/// <summary>
/// Positive, negative and edge-case tests for tenant identity, the ambient tenant accessor, tenant-scoped memory
/// and runs, tenant quotas, and the context-window trimmers and feature.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
[NonParallelizable]
public sealed class TenantAndContextEdgeCaseUnitTests
{
    private readonly List<string> _paths = [];
    private readonly List<IDisposable> _disposables = [];

    [TearDown]
    public void Cleanup()
    {
        foreach (var d in _disposables) d.Dispose();
        _disposables.Clear();
        SqliteConnection.ClearAllPools();
        foreach (var p in _paths)
            foreach (var f in new[] { p, p + "-wal", p + "-shm" })
                try { if (File.Exists(f)) File.Delete(f); } catch (IOException) { }
        _paths.Clear();
    }

    private string NewPath()
    {
        var p = Path.Combine(Path.GetTempPath(), $"myagents_tenant_{Guid.NewGuid():N}.db");
        _paths.Add(p);
        return p;
    }

    private static AgentMessage M(string role, string content) => new(role, content, null, null, null, null);

    // ======================= tenant identity and accessor =======================

    [TestCase("tenant-a")]
    [TestCase("Tenant With Spaces")]
    [TestCase("ünïcode")]
    public void TenantContext_AcceptsValidIds(string id)
    {
        Assert.That(new AgentTenantContext(id).TenantId, Is.EqualTo(id));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("a:b")]
    [TestCase(":")]
    public void TenantContext_RejectsInvalidIds(string? id)
    {
        Assert.Catch<ArgumentException>(() => _ = new AgentTenantContext(id!));
    }

    [Test]
    public void TenantContext_HasValueEquality()
    {
        Assert.That(new AgentTenantContext("t"), Is.EqualTo(new AgentTenantContext("t")));
        Assert.That(new AgentTenantContext("t"), Is.Not.EqualTo(new AgentTenantContext("T")));
    }

    [Test]
    public void Accessor_NestedScopesRestoreInOrder_AndDoubleDisposeIsHarmless()
    {
        var acc = new AsyncLocalAgentTenantContextAccessor();
        Assert.That(acc.Current, Is.Null);
        using (var outer = acc.BeginScope(new AgentTenantContext("a")))
        {
            Assert.That(acc.Current!.TenantId, Is.EqualTo("a"));
            var inner = acc.BeginScope(new AgentTenantContext("b"));
            Assert.That(acc.Current!.TenantId, Is.EqualTo("b"));
            using (acc.BeginScope(null))
                Assert.That(acc.Current, Is.Null);
            Assert.That(acc.Current!.TenantId, Is.EqualTo("b"));
            inner.Dispose();
            inner.Dispose();
            Assert.That(acc.Current!.TenantId, Is.EqualTo("a"));
        }
        Assert.That(acc.Current, Is.Null);
    }

    [Test]
    public async Task Accessor_FlowsIntoChildTasks_ButChildScopesDoNotLeakBack()
    {
        var acc = new AsyncLocalAgentTenantContextAccessor();
        using var _ = acc.BeginScope(new AgentTenantContext("parent"));

        var seen = await Task.Run(() => acc.Current?.TenantId);
        Assert.That(seen, Is.EqualTo("parent"));

        await Task.Run(() => { acc.BeginScope(new AgentTenantContext("child")); });
        Assert.That(acc.Current!.TenantId, Is.EqualTo("parent"), "A scope opened in a child task leaked into the parent.");
    }

    [Test]
    public async Task Accessor_ParallelFlowsAreIsolated()
    {
        var acc = new AsyncLocalAgentTenantContextAccessor();
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            using var s = acc.BeginScope(new AgentTenantContext("t" + i));
            await Task.Delay(5);
            return acc.Current!.TenantId == "t" + i;
        })));
        Assert.That(results, Is.All.True);
    }

    [Test]
    public void Accessor_InstancesAreIndependent()
    {
        var a = new AsyncLocalAgentTenantContextAccessor();
        var b = new AsyncLocalAgentTenantContextAccessor();
        using var _ = a.BeginScope(new AgentTenantContext("x"));
        Assert.That(b.Current, Is.Null);
    }

    // ======================= tenant-scoped memory =======================

    [Test]
    public void TenantMemory_RejectsNullsAndInvalidTenants()
    {
        var inner = new InMemoryMemoryStore();
        Assert.Throws<ArgumentNullException>(() => _ = new TenantScopedMemoryStore(null!, "t"));
        Assert.Throws<ArgumentNullException>(() => _ = new TenantScopedMemoryStore(inner, (AgentTenantContext)null!));
        Assert.Catch<ArgumentException>(() => _ = new TenantScopedMemoryStore(inner, "a:b"));
        Assert.Catch<ArgumentException>(() => _ = new TenantScopedMemoryStore(inner, " "));
    }

    [Test]
    public async Task TenantMemory_ReturnsCallerNamespace_AndPartitionsTheInnerStore()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = new InMemoryMemoryStore();
        var a = new TenantScopedMemoryStore(inner, "a");
        await a.SetAsync(new MemoryEntry("k", "notes", "hello"), ct);

        Assert.That((await a.GetAsync("notes", "k", ct))!.Namespace, Is.EqualTo("notes"));
        Assert.That((await a.SearchAsync("notes", null, 10, ct)).Single().Namespace, Is.EqualTo("notes"));
        Assert.That(await inner.GetAsync("notes", "k", ct), Is.Null, "The entry was written unscoped.");
        var scopedNamespace = $"tenant:{Convert.ToHexStringLower(Encoding.UTF8.GetBytes("a"))}:notes";
        Assert.That(await inner.GetAsync(scopedNamespace, "k", ct), Is.Not.Null);
    }

    [Test]
    public async Task TenantMemory_DeleteAndClear_OnlyAffectTheTenant()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = new InMemoryMemoryStore();
        var a = new TenantScopedMemoryStore(inner, "a");
        var b = new TenantScopedMemoryStore(inner, "b");
        await a.SetAsync(new MemoryEntry("k", "notes", "A"), ct);
        await b.SetAsync(new MemoryEntry("k", "notes", "B"), ct);

        await b.DeleteAsync("notes", "k", ct);
        Assert.That((await a.GetAsync("notes", "k", ct))!.Content, Is.EqualTo("A"));
        await b.SetAsync(new MemoryEntry("k2", "notes", "B2"), ct);
        await b.ClearAsync("notes", ct);
        Assert.That((await a.GetAsync("notes", "k", ct))!.Content, Is.EqualTo("A"));
        Assert.That(await b.SearchAsync("notes", null, 10, ct), Is.Empty);
    }

    [Test]
    public async Task TenantMemory_TenantCannotReachAnotherByCraftingANamespace()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = new InMemoryMemoryStore();
        var a = new TenantScopedMemoryStore(inner, "a");
        var b = new TenantScopedMemoryStore(inner, "b");
        await a.SetAsync(new MemoryEntry("secret", "notes", "A secret"), ct);

        Assert.That(await b.GetAsync("tenant:a:notes", "secret", ct), Is.Null);
        Assert.That(await b.GetAsync("../a/notes", "secret", ct), Is.Null);
    }

    [TestCase("vector")]
    [TestCase("sqlite")]
    public async Task TenantMemory_TenantIdsDifferingOnlyByCase_AreIsolated(string kind)
    {
        // Tenant identity is compared ordinally everywhere else (schedules, runs), so "Acme" and "acme" are different
        // tenants. The vector and SQLite stores treat namespaces case-insensitively.
        var ct = TestContext.CurrentContext.CancellationToken;
        IMemoryStore inner = kind == "vector"
            ? new VectorMemoryStore(new FixedEmbedder())
            : Track(new SqliteMemoryStore(NewPath(), new FixedEmbedder()));
        var upper = new TenantScopedMemoryStore(inner, "Acme");
        var lower = new TenantScopedMemoryStore(inner, "acme");
        await upper.SetAsync(new MemoryEntry("secret", "notes", "Acme's secret"), ct);

        Assert.That(await lower.GetAsync("notes", "secret", ct), Is.Null, "Tenant 'acme' read tenant 'Acme's entry.");
    }

    [TestCase("vector")]
    [TestCase("sqlite")]
    public async Task TenantMemory_SearchWithNullQuery_IsIsolatedAcrossCaseVariantTenants(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        IMemoryStore inner = kind == "vector"
            ? new VectorMemoryStore(new FixedEmbedder())
            : Track(new SqliteMemoryStore(NewPath(), new FixedEmbedder()));
        var upper = new TenantScopedMemoryStore(inner, "Acme");
        var lower = new TenantScopedMemoryStore(inner, "acme");

        await upper.SetAsync(new MemoryEntry("secret", "notes", "Acme's secret"), ct);
        await lower.SetAsync(new MemoryEntry("other", "notes", "acme's note"), ct);

        var lowerAll = await lower.SearchAsync("notes", query: null, maxResults: 10, ct);
        Assert.That(lowerAll.Select(e => e.Key), Is.EqualTo(new[] { "other" }));
        Assert.That(lowerAll.All(e => e.Namespace == "notes"), Is.True);
    }

    [Test]
    public async Task TenantMemory_BlankNamespace_IsRejectedLikeTheInnerStore()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = new InMemoryMemoryStore();
        await Assert.ThrowsAsync<ArgumentException>(async () => await inner.SetAsync(new MemoryEntry("k", " ", "x"), ct),
            "Precondition: the inner store rejects a blank namespace.");

        var a = new TenantScopedMemoryStore(inner, "a");
        await Assert.ThrowsAsync<ArgumentException>(async () => await a.SetAsync(new MemoryEntry("k", " ", "x"), ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await a.GetAsync("", "k", ct));
    }

    [Test]
    public async Task TenantMemory_NullEntry_Throws()
    {
        var a = new TenantScopedMemoryStore(new InMemoryMemoryStore(), "a");
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await a.SetAsync(null!));
        await Task.CompletedTask;
    }

    private T Track<T>(T d) where T : IDisposable { _disposables.Add(d); return d; }

    // ======================= tenant-scoped runs =======================

    private static IEnumerable<TestCaseData> Backends()
    {
        yield return new TestCaseData("memory").SetName("{m}(memory)");
        yield return new TestCaseData("sqlite").SetName("{m}(sqlite)");
    }

    private IAgentRunBackend Backend(string kind) =>
        kind == "memory" ? new InMemoryAgentRunBackend(TimeProvider.System) : new SqliteAgentRunBackend(NewPath());

    [TestCaseSource(nameof(Backends))]
    public async Task TenantRuns_IdempotencyKeys_ArePerTenant(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = Backend(kind);
        var a = new TenantScopedRunBackend(inner, "a");
        var b = new TenantScopedRunBackend(inner, "b");

        var ra = await a.SubmitAsync(new AgentRunRequest("h", "{}", IdempotencyKey: "same"), ct);
        var rb = await b.SubmitAsync(new AgentRunRequest("h", "{}", IdempotencyKey: "same"), ct);
        var ra2 = await a.SubmitAsync(new AgentRunRequest("h", "{}", IdempotencyKey: "same"), ct);

        Assert.That(rb.RunId, Is.Not.EqualTo(ra.RunId), "Tenant B was deduplicated onto tenant A's run.");
        Assert.That(rb.WasDeduplicated, Is.False);
        Assert.That(ra2.RunId, Is.EqualTo(ra.RunId));
        Assert.That(ra2.WasDeduplicated, Is.True);
        Assert.That(await b.GetAsync(rb.RunId, ct), Is.Not.Null);
    }

    [TestCaseSource(nameof(Backends))]
    public async Task TenantRuns_CrossTenantCancelResumeAndLeaseUseAreRefused(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = Backend(kind);
        var a = new TenantScopedRunBackend(inner, "a");
        var b = new TenantScopedRunBackend(inner, "b");

        var sub = await a.SubmitAsync(new AgentRunRequest("h", "{}"), ct);
        Assert.That(await b.CancelAsync(sub.RunId, ct), Is.False);
        Assert.That(await b.ResumeAsync(sub.RunId, "{}", ct), Is.False);
        Assert.That((await inner.GetAsync(sub.RunId, ct))!.Status, Is.EqualTo(AgentRunStatus.Queued));

        var lease = await a.ClaimAsync("w", TimeSpan.FromMinutes(1), ct);
        Assert.That(lease, Is.Not.Null);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await b.CompleteAsync(lease!, "{}", ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await b.SaveCheckpointAsync(lease!, "{}", ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await b.RenewLeaseAsync(lease!, TimeSpan.FromMinutes(1), ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await b.FailAsync(lease!, new AgentRunFailure("x", "y"), ct));
        Assert.That(await a.CompleteAsync(lease!, "{}", ct), Is.True);
    }

    [TestCaseSource(nameof(Backends))]
    public async Task TenantRuns_ClaimFilterForAnotherTenant_IsRejected(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var b = new TenantScopedRunBackend(Backend(kind), "b");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await b.ClaimAsync("w", TimeSpan.FromMinutes(1), new AgentRunClaimFilter(ScopeKey: "a"), ct));
    }

    [TestCaseSource(nameof(Backends))]
    public async Task TenantRuns_ListAndQueueDepths_AreScoped(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = Backend(kind);
        var a = new TenantScopedRunBackend(inner, "a");
        var b = new TenantScopedRunBackend(inner, "b");
        await a.SubmitAsync(new AgentRunRequest("h", "{}"), ct);
        await a.SubmitAsync(new AgentRunRequest("h", "{}"), ct);
        await b.SubmitAsync(new AgentRunRequest("h", "{}"), ct);

        var listed = await b.ListRunsAsync(new AgentRunQuery(ScopeKey: "a"), ct);
        Assert.That(listed.Select(r => r.Request.ScopeKey), Is.All.EqualTo("b"), "Asking for scope 'a' leaked tenant A's runs.");
        Assert.That(listed, Has.Count.EqualTo(1));

        var depths = await b.GetQueueDepthsAsync("a", ct);
        Assert.That(depths.Select(d => d.ScopeKey), Is.All.EqualTo("b"));
    }

    [TestCaseSource(nameof(Backends))]
    public async Task TenantRuns_BatchOperationsForAnotherScope_AreRejected(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var b = new TenantScopedRunBackend(Backend(kind), "b");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await b.GetBatchRunsAsync("batch", "a", ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await b.CancelBatchAsync("batch", "a", ct));
        Assert.That(await b.GetBatchRunsAsync("batch", "b", ct), Is.Empty);
    }

    [TestCaseSource(nameof(Backends))]
    public async Task TenantRuns_ReplayOfAnotherTenantsRun_ReturnsNull(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = Backend(kind);
        var a = new TenantScopedRunBackend(inner, "a");
        var b = new TenantScopedRunBackend(inner, "b");
        var sub = await a.SubmitAsync(new AgentRunRequest("h", "{}"), ct);
        var lease = await a.ClaimAsync("w", TimeSpan.FromMinutes(1), ct);
        await a.FailAsync(lease!, new AgentRunFailure("boom", "failed"), ct);

        Assert.That(await b.ReplayAsync(sub.RunId, ct), Is.Null);
        var replay = await a.ReplayAsync(sub.RunId, ct);
        Assert.That(replay, Is.Not.Null);
        Assert.That((await inner.GetAsync(replay!.RunId, ct))!.Request.ScopeKey, Is.EqualTo("a"));
    }

    [Test]
    public async Task TenantRuns_ConstructorAndArguments()
    {
        var inner = new InMemoryAgentRunBackend(TimeProvider.System);
        Assert.Throws<ArgumentNullException>(() => _ = new TenantScopedRunBackend(null!, "a"));
        Assert.Catch<ArgumentException>(() => _ = new TenantScopedRunBackend(inner, "a:b"));
        var a = new TenantScopedRunBackend(inner, "a");
        Assert.That(a.TenantId, Is.EqualTo("a"));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await a.SubmitAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await a.CompleteAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await a.ListRunsAsync(null!));
    }

    // ======================= quotas =======================

    [Test]
    public async Task Quota_LookupIsOrdinal_WithDefaultFallback()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var specific = new AgentTenantQuota(MaxOutstandingRuns: 2);
        var fallback = new AgentTenantQuota(MaxLeasedRuns: 1);
        var p = new InMemoryAgentTenantQuotaProvider(new Dictionary<string, AgentTenantQuota> { ["Acme"] = specific }, fallback);

        Assert.That(await p.GetQuotaAsync("Acme", ct), Is.SameAs(specific));
        Assert.That(await p.GetQuotaAsync("acme", ct), Is.SameAs(fallback));
        Assert.That(await new InMemoryAgentTenantQuotaProvider().GetQuotaAsync("x", ct), Is.Null);
        await Assert.ThrowsAsync<ArgumentException>(async () => await p.GetQuotaAsync(" ", ct));
    }

    [Test]
    public void Quota_InvalidValuesAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AgentTenantQuota(MaxOutstandingRuns: 0).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new AgentTenantQuota(MaxLeasedRuns: -1).Validate());
        Assert.DoesNotThrow(() => new AgentTenantQuota().Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new InMemoryAgentTenantQuotaProvider(null, new AgentTenantQuota(MaxLeasedRuns: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new InMemoryAgentTenantQuotaProvider(
            new Dictionary<string, AgentTenantQuota> { ["a"] = new(MaxOutstandingRuns: 0) }));
        Assert.Catch<ArgumentException>(() => _ = new InMemoryAgentTenantQuotaProvider(
            new Dictionary<string, AgentTenantQuota> { [" "] = new() }));
    }

    [Test]
    public async Task Quota_ProviderLimitsOneTenantWithoutAffectingAnother()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var options = new AgentRunBackendOptions
        {
            QuotaProvider = new InMemoryAgentTenantQuotaProvider(
                new Dictionary<string, AgentTenantQuota> { ["a"] = new(MaxOutstandingRuns: 1) }),
        };
        var inner = new SqliteAgentRunBackend(NewPath(), null, options);
        var a = new TenantScopedRunBackend(inner, "a");
        var b = new TenantScopedRunBackend(inner, "b");

        await a.SubmitAsync(new AgentRunRequest("h", "{}"), ct);
        await Assert.ThrowsAsync<AgentRunAdmissionRejectedException>(async () => await a.SubmitAsync(new AgentRunRequest("h", "{}"), ct));
        await b.SubmitAsync(new AgentRunRequest("h", "{}"), ct);
        await b.SubmitAsync(new AgentRunRequest("h", "{}"), ct);
    }

    // ======================= context window: sliding =======================

    [TestCase(0)]
    [TestCase(-1)]
    public void Sliding_RejectsNonPositiveWindow(int n)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new SlidingWindowTrimmer(n));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new ContextWindowFeature(n));
    }

    [Test]
    public async Task Sliding_WithinWindow_ReturnsTheSameInstance()
    {
        var msgs = new[] { M("system", "s"), M("user", "u1"), M("assistant", "a1") };
        var r = await new SlidingWindowTrimmer(2).TrimAsync(msgs);
        Assert.That(r, Is.SameAs(msgs));
        Assert.That(await new SlidingWindowTrimmer(1).TrimAsync([]), Is.Empty);
    }

    [Test]
    public async Task Sliding_KeepsNewestAndEverySystemMessage_SystemNotCounted()
    {
        var msgs = new[] { M("system", "s1"), M("user", "u1"), M("assistant", "a1"), M("SYSTEM", "s2"), M("user", "u2"), M("assistant", "a2") };
        var r = await new SlidingWindowTrimmer(2).TrimAsync(msgs);
        Assert.That(r.Select(m => m.Content), Does.Contain("s1").And.Contain("s2"));
        Assert.That(r.Where(m => !m.Role.Equals("system", StringComparison.OrdinalIgnoreCase)).Select(m => m.Content),
            Is.EqualTo(new[] { "u2", "a2" }));
    }

    [Test]
    public async Task Sliding_SystemMessagesKeepTheirOriginalPosition()
    {
        // Documented: "System messages (role == "system") are always retained at their original position."
        var msgs = new[] { M("user", "u1"), M("assistant", "a1"), M("user", "u2"), M("system", "mid-conversation instruction"), M("user", "u3") };
        var r = await new SlidingWindowTrimmer(2).TrimAsync(msgs);
        Assert.That(r.Select(m => m.Content), Is.EqualTo(new[] { "u2", "mid-conversation instruction", "u3" }));
    }

    [Test]
    public async Task Sliding_OnlySystemMessages_AreAllKept()
    {
        var msgs = Enumerable.Range(0, 5).Select(i => M("system", "s" + i)).ToArray();
        Assert.That(await new SlidingWindowTrimmer(1).TrimAsync(msgs), Has.Count.EqualTo(5));
    }

    // ======================= context window: token budget =======================

    [TestCase(0)]
    [TestCase(-5)]
    public void TokenBudget_RejectsNonPositiveBudget(int n)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new TokenBudgetTrimmer(n));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = ContextWindowFeature.WithTokenBudget(n));
    }

    [Test]
    public void CharacterCounter_RoundsUpWithAMinimumOfOne()
    {
        var c = new CharacterTokenCounter();
        Assert.That(c.CountTokens(""), Is.EqualTo(1));
        Assert.That(c.CountTokens("abcd"), Is.EqualTo(1));
        Assert.That(c.CountTokens("abcde"), Is.EqualTo(2));
        Assert.That(c.CountTokens(new string('x', 400)), Is.EqualTo(100));
        Assert.Throws<ArgumentNullException>(() => c.CountTokens(null!));
    }

    [Test]
    public async Task TokenBudget_DropsOldestUntilItFits_AndKeepsSystem()
    {
        var counter = new WordCounter();
        var msgs = new[] { M("system", "one two"), M("user", "a b c"), M("assistant", "d e f"), M("user", "g h") };
        // total = 2 + 3 + 3 + 2 = 10
        Assert.That(await new TokenBudgetTrimmer(10, counter).TrimAsync(msgs), Is.SameAs(msgs));

        var r = await new TokenBudgetTrimmer(7, counter).TrimAsync(msgs);
        Assert.That(r.Select(m => m.Content), Is.EqualTo(new[] { "one two", "d e f", "g h" }));

        var tight = await new TokenBudgetTrimmer(4, counter).TrimAsync(msgs);
        Assert.That(tight.Select(m => m.Content), Is.EqualTo(new[] { "one two", "g h" }));
    }

    [Test]
    public async Task TokenBudget_WhenNothingFits_ReturnsOnlySystemMessages()
    {
        var counter = new WordCounter();
        var msgs = new[] { M("system", "s s s"), M("user", "a b c d e") };
        var r = await new TokenBudgetTrimmer(2, counter).TrimAsync(msgs);
        Assert.That(r.Select(m => m.Role), Is.All.EqualTo("system"));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await new TokenBudgetTrimmer(5).TrimAsync(null!));
    }

    [Test]
    public async Task TokenBudget_ChargesBinaryContentParts()
    {
        var image = new AgentMessage("user", "", null, null, null, null) with
        {
            ContentParts = [new ImageAgentContent(new byte[3000], "image/png")],
        };
        var msgs = new[] { M("user", "older text"), image };
        // 3000 bytes -> 4000 base64 chars -> 1000 tokens, plus 1 for the empty Content (the counter's minimum),
        // since the message has no text part. The budget cannot fit it alongside anything else.
        var r = await new TokenBudgetTrimmer(1001).TrimAsync(msgs);
        Assert.That(r, Has.Count.EqualTo(1));
        Assert.That(r[0], Is.SameAs(image));
    }

    // ======================= context window feature in a session =======================

    [Test]
    public async Task Feature_TokenBudget_LimitsWhatTheModelReceives()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => "ok");
        await using var session = AgentTestKit.CreateSession(chat, "tb", [ContextWindowFeature.WithTokenBudget(10)]);
        var history = new List<AgentMessage>();
        for (var i = 0; i < 5; i++)
        {
            history.Add(M("user", new string('x', 16) + i)); // 5 tokens each under the 4-chars heuristic
            history.AddRange((await session.InvokeAsync(history, ct)).Output);
        }
        Assert.That(chat.MessageCounts.Max(), Is.LessThanOrEqualTo(3));
        Assert.That(chat.UserPrompts.Last(), Does.EndWith("4"), "The newest user message was trimmed away.");
    }

    [Test]
    public async Task Feature_Streaming_IsTrimmedToo()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => "ok");
        await using var session = AgentTestKit.CreateSession(chat, "st", [new ContextWindowFeature(maxMessages: 2)]);
        var history = Enumerable.Range(0, 6).Select(i => M(i % 2 == 0 ? "user" : "assistant", "m" + i)).Append(M("user", "last")).ToList();
        await foreach (var _ in session.InvokeStreamingAsync(history, ct)) { }
        Assert.That(chat.MessageCounts.Single(), Is.LessThanOrEqualTo(2));
        Assert.That(chat.UserPrompts.Single(), Is.EqualTo("last"));
    }

    [Test]
    public void Feature_NullTrimmer_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => _ = new ContextWindowFeature((IContextWindowTrimmer)null!));
    }

    [Test]
    public async Task Middleware_DefaultsToATwentyMessageWindow()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => "ok");
        await using var session = AgentTestKit.CreateSession(chat, "mw", [new MiddlewareFeature(new ContextWindowMiddleware())]);
        var history = Enumerable.Range(0, 30).Select(i => M(i % 2 == 0 ? "user" : "assistant", "m" + i)).Append(M("user", "last")).ToList();
        await session.InvokeAsync(history, ct);
        Assert.That(chat.MessageCounts.Single(), Is.EqualTo(20));
    }

    // ======================= helpers =======================

    /// <summary>Counts whitespace-separated words, so budgets are easy to reason about.</summary>
    private sealed class WordCounter : ITokenCounter
    {
        public int CountTokens(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private sealed class FixedEmbedder : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(_ => new Embedding<float>(new float[] { 1, 0 }))));
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
