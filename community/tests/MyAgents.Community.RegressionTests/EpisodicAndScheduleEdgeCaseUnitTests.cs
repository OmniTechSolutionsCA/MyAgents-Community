using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MyAgents.Core.Execution;
using MyAgents.Core.Memory;
using MyAgents.Memory;
using MyAgents.Runtime.Workers.Sqlite;

namespace MyAgents.Tests;

/// <summary>
/// Positive, negative and edge-case tests for episodic memory (store, recall, consolidation, tools),
/// the cron parser, the SQLite schedule store and the tenant-scoped schedule decorator.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
[NonParallelizable]
public sealed class EpisodicAndScheduleEdgeCaseUnitTests
{
    private readonly List<string> _paths = [];

    [TearDown]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        foreach (var p in _paths)
            foreach (var f in new[] { p, p + "-wal", p + "-shm" })
                try { if (File.Exists(f)) File.Delete(f); } catch (IOException) { }
        _paths.Clear();
    }

    private string NewPath()
    {
        var p = Path.Combine(Path.GetTempPath(), $"myagents_sched_{Guid.NewGuid():N}.db");
        _paths.Add(p);
        return p;
    }

    private static readonly DateTimeOffset T0 = new(2026, 11, 3, 8, 0, 0, TimeSpan.Zero);

    private static EpisodicMemoryStore Episodes(out InMemoryMemoryStore backing)
    {
        backing = new InMemoryMemoryStore();
        return new EpisodicMemoryStore(backing, new HybridMemoryRetriever(backing));
    }

    private static EpisodicMemoryEntry Ep(string id, string session, string summary, DateTimeOffset? at = null, double salience = 1.0,
        string[]? facts = null, string[]? entities = null, IReadOnlyDictionary<string, string>? meta = null) =>
        new(id, session, summary, facts ?? [], entities ?? [], at ?? DateTimeOffset.UtcNow, salience, meta);

    // ======================= episodic memory =======================

    [Test]
    public void Episodic_Constructor_RejectsNulls_AndBlankNamespaceFallsBackToDefault()
    {
        var s = new InMemoryMemoryStore();
        var r = new HybridMemoryRetriever(s);
        Assert.Throws<ArgumentNullException>(() => _ = new EpisodicMemoryStore(null!, r));
        Assert.Throws<ArgumentNullException>(() => _ = new EpisodicMemoryStore(s, null!));
        Assert.That(EpisodicMemoryStore.DefaultNamespace, Is.EqualTo("episodic-memory"));
    }

    [Test]
    public async Task Episodic_StoresUnderItsNamespace_WithMetadata()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var ep = Episodes(out var backing);
        var at = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        await ep.SaveEpisodeAsync(Ep("e1", "s1", "Talked about otters", at, 0.25, ["otters use tools"], ["otter"]), ct);

        var raw = await backing.GetAsync(EpisodicMemoryStore.DefaultNamespace, "e1", ct);
        Assert.That(raw, Is.Not.Null);
        Assert.That(raw!.Metadata!["session_id"], Is.EqualTo("s1"));
        Assert.That(raw.Metadata["salience"], Is.EqualTo("0.25"));
        Assert.That(raw.CreatedAt, Is.EqualTo(at));
        Assert.That(raw.Content, Does.Contain("otters use tools").And.Contain("otter"));
    }

    [Test]
    public async Task Episodic_SessionEpisodes_AreFilteredCaseInsensitivelyAndOrderedByTime()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var ep = Episodes(out _);
        await ep.SaveEpisodeAsync(Ep("late", "Sess", "b", T0.AddHours(2)), ct);
        await ep.SaveEpisodeAsync(Ep("early", "sess", "a", T0), ct);
        await ep.SaveEpisodeAsync(Ep("other", "x", "c", T0.AddHours(1)), ct);

        var list = await ep.GetSessionEpisodesAsync("SESS", ct);
        Assert.That(list.Select(e => e.EpisodeId), Is.EqualTo(new[] { "early", "late" }));
        Assert.That(await ep.GetSessionEpisodesAsync("nobody", ct), Is.Empty);
        await Assert.ThrowsAsync<ArgumentException>(async () => await ep.GetSessionEpisodesAsync(" ", ct));
    }

    [Test]
    public async Task Episodic_RoundTrip_PreservesFactsEntitiesSalienceAndTimestamp()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var ep = Episodes(out _);
        var at = new DateTimeOffset(2026, 9, 9, 9, 9, 9, TimeSpan.Zero);
        await ep.SaveEpisodeAsync(Ep("e", "s", "summary text", at, 0.75, ["fact one", "fact two"], ["Paris"]), ct);

        var back = (await ep.GetSessionEpisodesAsync("s", ct)).Single();
        Assert.That(back.KeyFacts, Is.EqualTo(new[] { "fact one", "fact two" }));
        Assert.That(back.Entities, Is.EqualTo(new[] { "Paris" }));
        Assert.That(back.Salience, Is.EqualTo(0.75));
        Assert.That(back.Timestamp, Is.EqualTo(at));
    }

    [Test]
    public async Task Episodic_RoundTrip_ReturnsTheOriginalSummary()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var ep = Episodes(out _);
        await ep.SaveEpisodeAsync(Ep("e", "s", "The user prefers tea.", facts: ["likes tea"], entities: ["tea"]), ct);
        var back = (await ep.GetSessionEpisodesAsync("s", ct)).Single();
        Assert.That(back.Summary, Is.EqualTo("The user prefers tea."));
    }

    [Test]
    public async Task Episodic_RoundTrip_PreservesCallerMetadata()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var ep = Episodes(out _);
        await ep.SaveEpisodeAsync(Ep("e", "s", "x", meta: new Dictionary<string, string> { ["source"] = "chat" }), ct);
        var back = (await ep.GetSessionEpisodesAsync("s", ct)).Single();
        Assert.That(back.Metadata, Is.Not.Null, "Caller metadata was dropped on read.");
        Assert.That(back.Metadata!["source"], Is.EqualTo("chat"));
    }

    [Test]
    public async Task Episodic_Salience_IsReadTheSameInAnyCulture()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var ep = Episodes(out _);
        await ep.SaveEpisodeAsync(Ep("e", "s", "otter", salience: 0.5), ct);

        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var back = (await ep.GetSessionEpisodesAsync("s", ct)).Single();
            Assert.That(back.Salience, Is.EqualTo(0.5), "Salience written as invariant '0.5' was read back with the current culture.");
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [Test]
    public async Task Recall_FindsByContent_AndIgnoresUnrelated()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var ep = Episodes(out _);
        await ep.SaveEpisodeAsync(Ep("otter", "s", "We discussed sea otters"), ct);
        await ep.SaveEpisodeAsync(Ep("tax", "s", "We discussed invoices"), ct);
        var r = await ep.RecallEpisodesAsync(new EpisodicRecallQuery("otters"), ct);
        Assert.That(r.Select(e => e.EpisodeId), Is.EqualTo(new[] { "otter" }));
        Assert.That(await ep.RecallEpisodesAsync(new EpisodicRecallQuery("zebra"), ct), Is.Empty);
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await ep.RecallEpisodesAsync(null!, ct));
    }

    [Test]
    public async Task Recall_AppliesSessionSalienceAgeAndMaxFilters()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var ep = Episodes(out _);
        var now = DateTimeOffset.UtcNow;
        await ep.SaveEpisodeAsync(Ep("a", "s1", "otter alpha", now, 0.9), ct);
        await ep.SaveEpisodeAsync(Ep("b", "s2", "otter beta", now, 0.9), ct);
        await ep.SaveEpisodeAsync(Ep("low", "s1", "otter gamma", now, 0.1), ct);
        await ep.SaveEpisodeAsync(Ep("old", "s1", "otter delta", now.AddDays(-30), 0.9), ct);

        Assert.That((await ep.RecallEpisodesAsync(new EpisodicRecallQuery("otter", SessionIdFilter: "S2"), ct)).Select(e => e.EpisodeId),
            Is.EqualTo(new[] { "b" }));
        Assert.That((await ep.RecallEpisodesAsync(new EpisodicRecallQuery("otter", MinSalience: 0.5), ct)).Select(e => e.EpisodeId),
            Does.Not.Contain("low"));
        Assert.That((await ep.RecallEpisodesAsync(new EpisodicRecallQuery("otter", MaxAge: TimeSpan.FromDays(1)), ct)).Select(e => e.EpisodeId),
            Does.Not.Contain("old"));
        Assert.That(await ep.RecallEpisodesAsync(new EpisodicRecallQuery("otter", MaxEpisodes: 2), ct), Has.Count.EqualTo(2));
    }

    [Test]
    public async Task Recall_ZeroMaxEpisodes_ReturnsNothing()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var ep = Episodes(out _);
        await ep.SaveEpisodeAsync(Ep("a", "s", "otter"), ct);
        Assert.That(await ep.RecallEpisodesAsync(new EpisodicRecallQuery("otter", MaxEpisodes: 0), ct), Is.Empty);
    }

    [Test]
    public async Task Recall_SessionFilter_FindsAMatchRankedBelowOtherSessions()
    {
        // Session "busy" has many strongly matching episodes; session "quiet" has one weaker match.
        // Filtering by "quiet" must still find it.
        var ct = TestContext.CurrentContext.CancellationToken;
        var ep = Episodes(out _);
        for (var i = 0; i < 6; i++)
            await ep.SaveEpisodeAsync(Ep("busy-" + i, "busy", "otter otter otter"), ct);
        await ep.SaveEpisodeAsync(Ep("quiet-1", "quiet", "a long note that mentions an otter only once among many other unrelated words"), ct);

        var r = await ep.RecallEpisodesAsync(new EpisodicRecallQuery("otter", SessionIdFilter: "quiet", MaxEpisodes: 1), ct);
        Assert.That(r.Select(e => e.EpisodeId), Is.EqualTo(new[] { "quiet-1" }));
    }

    [Test]
    public async Task Consolidate_MergesOldEpisodesIntoOneMilestone()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var ep = Episodes(out _);
        var now = DateTimeOffset.UtcNow;
        await ep.SaveEpisodeAsync(Ep("o1", "s", "first", now.AddDays(-10), 0.2, ["Fact A"], ["X"]), ct);
        await ep.SaveEpisodeAsync(Ep("o2", "s", "second", now.AddDays(-9), 0.8, ["fact a", "Fact B"], ["x", "Y"]), ct);
        await ep.SaveEpisodeAsync(Ep("o3", "s", "third", now.AddDays(-8), 0.5), ct);
        await ep.SaveEpisodeAsync(Ep("fresh", "s", "recent", now), ct);
        await ep.SaveEpisodeAsync(Ep("elsewhere", "t", "other session", now.AddDays(-10)), ct);

        await ep.ConsolidateEpisodesAsync("s", TimeSpan.FromDays(1), ct);

        var list = await ep.GetSessionEpisodesAsync("s", ct);
        Assert.That(list.Select(e => e.EpisodeId), Has.None.StartsWith("o"));
        var milestone = list.Single(e => e.EpisodeId.StartsWith("consolidated-", StringComparison.Ordinal));
        Assert.That(list.Select(e => e.EpisodeId), Does.Contain("fresh"));
        Assert.That(milestone.KeyFacts, Is.EquivalentTo(new[] { "Fact A", "Fact B" }));
        Assert.That(milestone.Entities, Is.EquivalentTo(new[] { "X", "Y" }));
        Assert.That(milestone.Salience, Is.EqualTo(0.8));
        Assert.That(milestone.Timestamp, Is.EqualTo(now.AddDays(-8)).Within(TimeSpan.FromSeconds(1)));
        Assert.That(milestone.Summary, Does.Contain("first").And.Contain("second").And.Contain("third"));
        Assert.That((await ep.GetSessionEpisodesAsync("t", ct)).Single().EpisodeId, Is.EqualTo("elsewhere"));

        var recalled = await ep.RecallEpisodesAsync(new EpisodicRecallQuery("second"), ct);
        Assert.That(recalled.Select(e => e.EpisodeId), Has.None.EqualTo("o2"), "A consolidated episode is still recalled.");
    }

    [Test]
    public async Task Consolidate_WithAtMostOneOldEpisode_DoesNothing()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var ep = Episodes(out _);
        await ep.SaveEpisodeAsync(Ep("o1", "s", "only old", DateTimeOffset.UtcNow.AddDays(-5)), ct);
        await ep.SaveEpisodeAsync(Ep("n", "s", "new"), ct);
        await ep.ConsolidateEpisodesAsync("s", TimeSpan.FromDays(1), ct);
        Assert.That((await ep.GetSessionEpisodesAsync("s", ct)).Select(e => e.EpisodeId), Is.EquivalentTo(new[] { "o1", "n" }));
        await ep.ConsolidateEpisodesAsync("nobody", TimeSpan.Zero, ct);
        await Assert.ThrowsAsync<ArgumentException>(async () => await ep.ConsolidateEpisodesAsync("", TimeSpan.Zero, ct));
    }

    [Test]
    public async Task SaveTool_PersistsAndRecallToolFindsIt()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var ep = Episodes(out _);
        var save = new SaveEpisodicFactTool(ep);
        var recall = new RecallEpisodicMemoriesTool(ep);

        var saved = JsonDocument.Parse(await save.InvokeAsync(
            """{"session_id":"s1","summary":"User loves otters","key_facts":["loves otters"," ",""],"entities":["otter"],"salience":0.4}""", ct)).RootElement;
        Assert.That(saved.GetProperty("status").GetString(), Is.EqualTo("success"));
        var id = saved.GetProperty("episode_id").GetString();

        var stored = (await ep.GetSessionEpisodesAsync("s1", ct)).Single();
        Assert.That(stored.EpisodeId, Is.EqualTo(id));
        Assert.That(stored.KeyFacts, Is.EqualTo(new[] { "loves otters" }), "Blank facts should be dropped.");
        Assert.That(stored.Salience, Is.EqualTo(0.4));

        var found = JsonDocument.Parse(await recall.InvokeAsync("""{"query":"otters","session_id":"s1","max_episodes":3}""", ct)).RootElement;
        Assert.That(found.GetProperty("status").GetString(), Is.EqualTo("success"));
        Assert.That(found.GetProperty("count").GetInt32(), Is.EqualTo(1));
        Assert.That(found.GetProperty("episodes")[0].GetProperty("episode_id").GetString(), Is.EqualTo(id));
    }

    [TestCase("""{"session_id":"","summary":"x"}""")]
    [TestCase("""{"session_id":"s","summary":"  "}""")]
    [TestCase("""{"summary":"x"}""")]
    [TestCase("nope")]
    public async Task SaveTool_BadInput_ReturnsErrorAndSavesNothing(string args)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var ep = Episodes(out var backing);
        var json = JsonDocument.Parse(await new SaveEpisodicFactTool(ep).InvokeAsync(args, ct)).RootElement;
        Assert.That(json.GetProperty("status").GetString(), Is.EqualTo("error"));
        Assert.That(await backing.SearchAsync(EpisodicMemoryStore.DefaultNamespace, null, 10, ct), Is.Empty);
    }

    [TestCase("""{"query":""}""")]
    [TestCase("""{}""")]
    [TestCase("[1,2]")]
    public async Task RecallTool_BadInput_ReturnsError(string args)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var json = JsonDocument.Parse(await new RecallEpisodicMemoriesTool(Episodes(out _)).InvokeAsync(args, ct)).RootElement;
        Assert.That(json.GetProperty("status").GetString(), Is.EqualTo("error"));
    }

    [Test]
    public void EpisodicTools_RejectNullStore_AndHaveSchemas()
    {
        Assert.Throws<ArgumentNullException>(() => _ = new SaveEpisodicFactTool(null!));
        Assert.Throws<ArgumentNullException>(() => _ = new RecallEpisodicMemoriesTool(null!));
        Assert.Throws<ArgumentNullException>(() => _ = new EpisodicMemoryFeature(null!));
        var ep = Episodes(out _);
        Assert.That(new SaveEpisodicFactTool(ep).Name, Is.EqualTo("save_episodic_fact"));
        Assert.That(new RecallEpisodicMemoriesTool(ep).Name, Is.EqualTo("recall_past_episodes"));
        foreach (var schema in new[] { new SaveEpisodicFactTool(ep).ParametersSchemaJson!, new RecallEpisodicMemoriesTool(ep).ParametersSchemaJson! })
            Assert.That(JsonDocument.Parse(schema).RootElement.GetProperty("type").GetString(), Is.EqualTo("object"));
    }

    // ======================= cron =======================

    [TestCase("* * * * *", "2026-11-03T08:00:30Z", "2026-11-03T08:01:00Z")]
    [TestCase("0 9 * * *", "2026-11-03T09:00:00Z", "2026-11-04T09:00:00Z")] // strictly after
    [TestCase("0 9 * * *", "2026-11-03T08:59:59Z", "2026-11-03T09:00:00Z")]
    [TestCase("*/15 * * * *", "2026-11-03T08:16:00Z", "2026-11-03T08:30:00Z")]
    [TestCase("5/20 * * * *", "2026-11-03T08:26:00Z", "2026-11-03T08:45:00Z")]
    [TestCase("10-20/5 8 * * *", "2026-11-03T08:11:00Z", "2026-11-03T08:15:00Z")]
    [TestCase("0 0 1 * *", "2026-12-15T00:00:00Z", "2027-01-01T00:00:00Z")] // year rollover
    [TestCase("0 0 29 2 *", "2026-03-01T00:00:00Z", "2028-02-29T00:00:00Z")] // next leap day
    [TestCase("0 0 31 * *", "2026-04-01T00:00:00Z", "2026-05-31T00:00:00Z")] // skips 30-day months
    [TestCase("0 12 * * 1-5", "2026-11-06T13:00:00Z", "2026-11-09T12:00:00Z")] // Friday afternoon -> Monday
    [TestCase("0 12 * * 7", "2026-11-03T00:00:00Z", "2026-11-08T12:00:00Z")] // 7 = Sunday
    [TestCase("0 12 * * 0", "2026-11-03T00:00:00Z", "2026-11-08T12:00:00Z")] // 0 = Sunday
    [TestCase("0 0 13 * 5", "2026-11-01T00:00:00Z", "2026-11-06T00:00:00Z")] // dom OR dow when both restricted
    [TestCase("30 23 * * *", "2026-11-03T23:30:00+02:00", "2026-11-03T23:30:00Z")] // non-UTC input
    [TestCase("0,30 * * * *", "2026-11-03T08:01:00Z", "2026-11-03T08:30:00Z")]
    public void Cron_NextOccurrence(string expr, string after, string expected)
    {
        var next = CronSchedule.Parse(expr).GetNextOccurrenceUtc(DateTimeOffset.Parse(after, CultureInfo.InvariantCulture));
        Assert.That(next, Is.EqualTo(DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture)));
        Assert.That(next.Offset, Is.EqualTo(TimeSpan.Zero));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("* * * *")]
    [TestCase("* * * * * *")]
    [TestCase("60 * * * *")]
    [TestCase("* 24 * * *")]
    [TestCase("* * 0 * *")]
    [TestCase("* * 32 * *")]
    [TestCase("* * * 13 *")]
    [TestCase("* * * * 8")]
    [TestCase("*/0 * * * *")]
    [TestCase("5-1 * * * *")]
    [TestCase("-1 * * * *")]
    [TestCase("1,,2 * * * *")]
    [TestCase("a * * * *")]
    [TestCase("* * * JAN *")]
    [TestCase("* * * * MON")]
    [TestCase("+5 * * * *")]
    public void Cron_InvalidExpressions_AreRejected(string? expr)
    {
        Assert.That(CronSchedule.TryParse(expr, out var s), Is.False);
        Assert.That(s, Is.Null);
        Assert.Throws<FormatException>(() => CronSchedule.Parse(expr!));
    }

    [Test]
    public void Cron_Expression_IsNormalized()
    {
        Assert.That(CronSchedule.Parse("  0   9 *  * * ").Expression, Is.EqualTo("0 9 * * *"));
    }

    [Test]
    public void Cron_ImpossibleDate_ParsesButHasNoOccurrence()
    {
        var s = CronSchedule.Parse("0 0 30 2 *");
        Assert.Throws<InvalidOperationException>(() => s.GetNextOccurrenceUtc(T0));
    }

    // ======================= SQLite schedule store =======================

    private static AgentScheduleDefinition Def(string id = "job", string cron = "0 9 * * *", string? scope = null) =>
        new(id, cron, "handler", "{}", scope);

    [Test]
    public async Task Store_RejectsInvalidDefinitions()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = new SqliteAgentScheduleStore(NewPath(), new ManualClock(T0));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await s.UpsertAsync(null!, ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.UpsertAsync(Def(id: " "), ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.UpsertAsync(Def() with { HandlerId = "" }, ct));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await s.UpsertAsync(Def() with { InputJson = null! }, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await s.UpsertAsync(Def() with { MaxAttempts = 0 }, ct));
        await Assert.ThrowsAsync<FormatException>(async () => await s.UpsertAsync(Def(cron: "bad"), ct));
        Assert.That(await s.ListAsync(ct), Is.Empty);
        Assert.Throws<ArgumentException>(() => _ = new SqliteAgentScheduleStore(" "));
    }

    [Test]
    public async Task Store_RoundTripsEveryField()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = NewPath();
        var def = new AgentScheduleDefinition("job", "0  9 * * *", "h", """{"a":1}""", "tenant-a", 5, MissedOccurrencePolicy.CatchUpAll);
        var rec = await new SqliteAgentScheduleStore(path, new ManualClock(T0)).UpsertAsync(def, ct);
        Assert.That(rec.Definition.CronExpression, Is.EqualTo("0 9 * * *"));
        Assert.That(rec.Status, Is.EqualTo(AgentScheduleStatus.Active));
        Assert.That(rec.CreatedAtUtc, Is.EqualTo(T0));
        Assert.That(rec.LastTriggeredAtUtc, Is.Null);

        var back = await new SqliteAgentScheduleStore(path, new ManualClock(T0)).GetAsync("job", ct);
        Assert.That(back!.Definition, Is.EqualTo(def with { CronExpression = "0 9 * * *" }));
        Assert.That(back.NextRunAtUtc, Is.EqualTo(rec.NextRunAtUtc));
    }

    [Test]
    public async Task Store_UpsertExisting_KeepsCreatedAtStatusAndLastTriggered()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var clock = new ManualClock(T0);
        var s = new SqliteAgentScheduleStore(NewPath(), clock);
        var first = await s.UpsertAsync(Def(), ct);
        await s.TryAdvanceAsync("job", first.NextRunAtUtc, first.NextRunAtUtc.AddDays(1), first.NextRunAtUtc, ct);
        await s.PauseAsync("job", ct);

        clock.Advance(TimeSpan.FromDays(3));
        var second = await s.UpsertAsync(Def(cron: "0 10 * * *"), ct);

        Assert.That(second.CreatedAtUtc, Is.EqualTo(T0));
        Assert.That(second.UpdatedAtUtc, Is.EqualTo(T0.AddDays(3)));
        Assert.That(second.Status, Is.EqualTo(AgentScheduleStatus.Paused), "Re-upserting resumed a paused schedule.");
        Assert.That(second.LastTriggeredAtUtc, Is.EqualTo(first.NextRunAtUtc));
        Assert.That(second.NextRunAtUtc, Is.EqualTo(new DateTimeOffset(2026, 11, 6, 10, 0, 0, TimeSpan.Zero)));
        Assert.That(await s.ListAsync(ct), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Store_PauseResume_AreIdempotentAndResumeRecomputesFromNow()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var clock = new ManualClock(T0);
        var s = new SqliteAgentScheduleStore(NewPath(), clock);
        await s.UpsertAsync(Def(), ct);

        Assert.That(await s.ResumeAsync("job", ct), Is.False, "Resuming an active schedule should report no change.");
        Assert.That(await s.PauseAsync("job", ct), Is.True);
        Assert.That(await s.PauseAsync("job", ct), Is.False);
        Assert.That(await s.PauseAsync("missing", ct), Is.False);
        Assert.That(await s.ResumeAsync("missing", ct), Is.False);

        clock.Set(T0.AddDays(2).AddHours(5)); // 2026-11-05 13:00
        Assert.That(await s.ResumeAsync("job", ct), Is.True);
        Assert.That((await s.GetAsync("job", ct))!.NextRunAtUtc, Is.EqualTo(new DateTimeOffset(2026, 11, 6, 9, 0, 0, TimeSpan.Zero)));
    }

    [Test]
    public async Task Store_TryAdvance_RequiresMatchingWatermarkAndActiveStatus()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = new SqliteAgentScheduleStore(NewPath(), new ManualClock(T0));
        var rec = await s.UpsertAsync(Def(), ct);
        var next = rec.NextRunAtUtc.AddDays(1);

        Assert.That(await s.TryAdvanceAsync("job", rec.NextRunAtUtc.AddMinutes(1), next, rec.NextRunAtUtc, ct), Is.False);
        Assert.That(await s.TryAdvanceAsync("missing", rec.NextRunAtUtc, next, rec.NextRunAtUtc, ct), Is.False);
        // Same instant expressed with a different offset still matches.
        Assert.That(await s.TryAdvanceAsync("job", rec.NextRunAtUtc.ToOffset(TimeSpan.FromHours(5)), next, rec.NextRunAtUtc, ct), Is.True);
        Assert.That(await s.TryAdvanceAsync("job", rec.NextRunAtUtc, next.AddDays(1), rec.NextRunAtUtc, ct), Is.False);

        await s.PauseAsync("job", ct);
        Assert.That(await s.TryAdvanceAsync("job", next, next.AddDays(1), next, ct), Is.False, "A paused schedule was advanced.");
    }

    [Test]
    public async Task Store_ListDue_IsInclusiveOrderedAndAcceptsAnyOffset()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = new SqliteAgentScheduleStore(NewPath(), new ManualClock(T0));
        await s.UpsertAsync(Def("b-nine", "0 9 * * *"), ct);
        await s.UpsertAsync(Def("a-nine", "0 9 * * *"), ct);
        await s.UpsertAsync(Def("half-eight", "30 8 * * *"), ct);
        await s.UpsertAsync(Def("later", "0 12 * * *"), ct);

        var at9 = new DateTimeOffset(2026, 11, 3, 9, 0, 0, TimeSpan.Zero);
        Assert.That((await s.ListDueAsync(at9, ct)).Select(r => r.Definition.ScheduleId),
            Is.EqualTo(new[] { "half-eight", "a-nine", "b-nine" }));
        Assert.That((await s.ListDueAsync(at9.ToOffset(TimeSpan.FromHours(-7)), ct)), Has.Count.EqualTo(3));
        Assert.That(await s.ListDueAsync(at9.AddTicks(-1).AddMinutes(-30), ct), Is.Empty);
    }

    [Test]
    public async Task Store_Remove_AndArgumentChecks()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = new SqliteAgentScheduleStore(NewPath(), new ManualClock(T0));
        await s.UpsertAsync(Def(), ct);
        Assert.That(await s.RemoveAsync("job", ct), Is.True);
        Assert.That(await s.RemoveAsync("job", ct), Is.False);
        Assert.That(await s.GetAsync("job", ct), Is.Null);
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.GetAsync("", ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.RemoveAsync(" ", ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.PauseAsync("", ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.TryAdvanceAsync("", T0, T0, T0, ct));
    }

    [Test]
    public async Task Store_ScheduleIds_AreCaseSensitive()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = new SqliteAgentScheduleStore(NewPath(), new ManualClock(T0));
        await s.UpsertAsync(Def("Job"), ct);
        await s.UpsertAsync(Def("job"), ct);
        Assert.That(await s.ListAsync(ct), Has.Count.EqualTo(2));
    }

    [Test]
    public async Task Store_ConcurrentAdvance_OnlyOneWins()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = NewPath();
        var rec = await new SqliteAgentScheduleStore(path, new ManualClock(T0)).UpsertAsync(Def(), ct);
        var stores = Enumerable.Range(0, 8).Select(_ => new SqliteAgentScheduleStore(path, new ManualClock(T0))).ToArray();
        var results = await Task.WhenAll(stores.Select(st =>
            st.TryAdvanceAsync("job", rec.NextRunAtUtc, rec.NextRunAtUtc.AddDays(1), rec.NextRunAtUtc, ct).AsTask()));
        Assert.That(results.Count(r => r), Is.EqualTo(1));
    }

    // ======================= tenant-scoped schedule store =======================

    [Test]
    public async Task Tenant_StampsScope_AndHidesOtherTenants()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = new SqliteAgentScheduleStore(NewPath(), new ManualClock(T0));
        var a = new TenantScopedScheduleStore(inner, "tenant-a");
        var b = new TenantScopedScheduleStore(inner, "tenant-b");

        var rec = await a.UpsertAsync(Def("a-job"), ct);
        Assert.That(rec.Definition.ScopeKey, Is.EqualTo("tenant-a"));
        await b.UpsertAsync(Def("b-job"), ct);

        Assert.That((await a.ListAsync(ct)).Select(r => r.Definition.ScheduleId), Is.EqualTo(new[] { "a-job" }));
        Assert.That(await b.GetAsync("a-job", ct), Is.Null);
        Assert.That(await b.PauseAsync("a-job", ct), Is.False);
        Assert.That(await b.ResumeAsync("a-job", ct), Is.False);
        Assert.That(await b.RemoveAsync("a-job", ct), Is.False);
        Assert.That(await b.TryAdvanceAsync("a-job", rec.NextRunAtUtc, rec.NextRunAtUtc.AddDays(1), rec.NextRunAtUtc, ct), Is.False);
        Assert.That((await b.ListDueAsync(T0.AddDays(1), ct)).Select(r => r.Definition.ScheduleId), Is.EqualTo(new[] { "b-job" }));
        Assert.That(await inner.GetAsync("a-job", ct), Is.Not.Null);
        Assert.That((await inner.GetAsync("a-job", ct))!.Status, Is.EqualTo(AgentScheduleStatus.Active));
    }

    [Test]
    public async Task Tenant_ForeignScopeKey_IsRejected_AndTenantIsCaseSensitive()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = new SqliteAgentScheduleStore(NewPath(), new ManualClock(T0));
        var a = new TenantScopedScheduleStore(inner, "tenant-a");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await a.UpsertAsync(Def(scope: "tenant-b"), ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await a.UpsertAsync(Def(scope: "TENANT-A"), ct));
        Assert.That((await a.UpsertAsync(Def(scope: "tenant-a"), ct)).Definition.ScopeKey, Is.EqualTo("tenant-a"));
        Assert.Throws<ArgumentNullException>(() => _ = new TenantScopedScheduleStore(null!, "t"));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await a.UpsertAsync(null!, ct));
    }

    [Test]
    public async Task Tenant_CannotOverwriteAnotherTenantsScheduleWithTheSameId()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = new SqliteAgentScheduleStore(NewPath(), new ManualClock(T0));
        var a = new TenantScopedScheduleStore(inner, "tenant-a");
        var b = new TenantScopedScheduleStore(inner, "tenant-b");
        await a.UpsertAsync(new AgentScheduleDefinition("daily", "0 9 * * *", "a-handler", """{"owner":"a"}"""), ct);

        try
        {
            await b.UpsertAsync(new AgentScheduleDefinition("daily", "* * * * *", "b-handler", """{"owner":"b"}"""), ct);
        }
        catch (UnauthorizedAccessException)
        {
            // Rejecting the write is an acceptable outcome.
        }
        catch (InvalidOperationException)
        {
            // So is reporting a conflict.
        }

        var aView = await a.GetAsync("daily", ct);
        Assert.That(aView, Is.Not.Null, "Tenant B's upsert took over tenant A's schedule.");
        Assert.That(aView!.Definition.HandlerId, Is.EqualTo("a-handler"));
    }

    [Test]
    public void Tenant_BlankTenantId_IsRejected()
    {
        var inner = new SqliteAgentScheduleStore(NewPath(), new ManualClock(T0));
        Assert.Catch<ArgumentException>(() => _ = new TenantScopedScheduleStore(inner, " "));
    }

    [Test]
    public async Task Tenant_CannotClaimUnscopedSchedule()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = new SqliteAgentScheduleStore(NewPath(), new ManualClock(T0));
        await inner.UpsertAsync(new AgentScheduleDefinition("shared", "0 9 * * *", "sys-handler", """{"sys":true}"""), ct);

        var tenant = new TenantScopedScheduleStore(inner, "tenant-a");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await tenant.UpsertAsync(new AgentScheduleDefinition("shared", "* * * * *", "a-handler", "{}"), ct));

        var record = await inner.GetAsync("shared", ct);
        Assert.That(record?.Definition.ScopeKey, Is.Null);
        Assert.That(record?.Definition.HandlerId, Is.EqualTo("sys-handler"));
    }

    [Test]
    public async Task Store_DirectUpsert_RejectsScopeChange()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var store = new SqliteAgentScheduleStore(NewPath(), new ManualClock(T0));

        await store.UpsertAsync(new AgentScheduleDefinition("s1", "0 * * * *", "h1", "{}", ScopeKey: "tenant-a"), ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await store.UpsertAsync(new AgentScheduleDefinition("s1", "0 * * * *", "h2", "{}", ScopeKey: "tenant-b"), ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await store.UpsertAsync(new AgentScheduleDefinition("s1", "0 * * * *", "h2", "{}", ScopeKey: null), ct));

        await store.UpsertAsync(new AgentScheduleDefinition("s2", "0 * * * *", "h1", "{}", ScopeKey: null), ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await store.UpsertAsync(new AgentScheduleDefinition("s2", "0 * * * *", "h2", "{}", ScopeKey: "tenant-a"), ct));
    }

    [Test]
    public async Task Tenant_ConcurrentCrossTenantUpserts_OnlyOneWins()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = new SqliteAgentScheduleStore(NewPath(), new ManualClock(T0));
        var tenants = Enumerable.Range(0, 5)
            .Select(i => new TenantScopedScheduleStore(inner, $"tenant-{i}"))
            .ToArray();

        var results = await Task.WhenAll(tenants.Select(async (t, i) =>
        {
            try
            {
                await t.UpsertAsync(new AgentScheduleDefinition("race", "0 * * * *", $"h-{i}", "{}"), ct);
                return (Success: true, Tenant: $"tenant-{i}");
            }
            catch (UnauthorizedAccessException)
            {
                return (Success: false, Tenant: $"tenant-{i}");
            }
        }));

        var winners = results.Where(r => r.Success).ToArray();
        Assert.That(winners, Has.Length.EqualTo(1));
        var stored = await inner.GetAsync("race", ct);
        Assert.That(stored?.Definition.ScopeKey, Is.EqualTo(winners[0].Tenant));
    }
}
