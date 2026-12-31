using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Memory;
using MyAgents.Memory;
using MyAgents.Runtime.Workers.Sqlite;

namespace MyAgents.Tests;

/// <summary>Episodic memory recall, and the SQLite schedule store's due times, pausing and idempotent advance.</summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class EpisodicAndScheduleUnitTests
{
    private static string TempPath(string name) =>
        Path.Combine(Path.GetTempPath(), $"myagents_{name}_{Guid.NewGuid():N}.db");

    private static void TryDelete(string path)
    {
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
        {
            try
            {
                if (File.Exists(file))
                    File.Delete(file);
            }
            catch (IOException)
            {
                // Best effort: the OS may still hold the file briefly.
            }
        }
    }

    [Test]
    public async Task Episodic_RecallReturnsTheEpisodeThatMatchesTheQuery()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var store = new MyAgents.Core.Memory.InMemoryMemoryStore();
        var episodes = new EpisodicMemoryStore(store, new HybridMemoryRetriever(store));
        var when = DateTimeOffset.Parse("2026-11-01T10:00:00Z");

        await episodes.SaveEpisodeAsync(new EpisodicMemoryEntry(
            "ep-otters", "session-1", "The user asked about sea otters and tool use.",
            ["sea otters use tools"], ["sea otters"], when), ct);
        await episodes.SaveEpisodeAsync(new EpisodicMemoryEntry(
            "ep-invoices", "session-1", "The user asked about invoice totals.",
            ["invoices are due monthly"], ["invoices"], when), ct);

        var recalled = await episodes.RecallEpisodesAsync(new EpisodicRecallQuery("sea otters"), ct);

        Assert.That(recalled.Select(e => e.EpisodeId), Does.Contain("ep-otters"), "The matching episode was not recalled.");
        Assert.That(recalled.Select(e => e.EpisodeId), Does.Not.Contain("ep-invoices"), "An unrelated episode was recalled.");
    }

    [Test]
    public async Task Schedule_IsDueOnlyAfterItsNextRunTime()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("schedule-due");
        try
        {
            var clock = new ManualClock(DateTimeOffset.Parse("2026-11-03T08:00:00Z"));
            var store = new SqliteAgentScheduleStore(path, clock);

            var record = await store.UpsertAsync(
                new AgentScheduleDefinition("daily-report", "0 9 * * *", "report", "{}"), ct);

            Assert.That(record.NextRunAtUtc, Is.EqualTo(DateTimeOffset.Parse("2026-11-03T09:00:00Z")),
                "The next run is not the next 09:00 UTC.");
            Assert.That(await store.ListDueAsync(DateTimeOffset.Parse("2026-11-03T08:30:00Z"), ct), Is.Empty,
                "The schedule was due before its run time.");

            var due = await store.ListDueAsync(DateTimeOffset.Parse("2026-11-03T09:05:00Z"), ct);
            Assert.That(due.Select(d => d.Definition.ScheduleId), Does.Contain("daily-report"));
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Test]
    public async Task Schedule_PausedSchedulesAreNotDueUntilResumed()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("schedule-pause");
        try
        {
            var clock = new ManualClock(DateTimeOffset.Parse("2026-11-03T08:00:00Z"));
            var store = new SqliteAgentScheduleStore(path, clock);
            await store.UpsertAsync(new AgentScheduleDefinition("daily-report", "0 9 * * *", "report", "{}"), ct);
            var afterRun = DateTimeOffset.Parse("2026-11-03T09:05:00Z");

            Assert.That(await store.PauseAsync("daily-report", ct), Is.True);
            Assert.That((await store.ListDueAsync(afterRun, ct)).Select(d => d.Definition.ScheduleId),
                Does.Not.Contain("daily-report"), "A paused schedule was due.");

            Assert.That(await store.ResumeAsync("daily-report", ct), Is.True);
            Assert.That((await store.ListDueAsync(afterRun, ct)).Select(d => d.Definition.ScheduleId),
                Does.Contain("daily-report"), "A resumed schedule was not due.");
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Test]
    public async Task Schedule_AdvanceHappensOnlyOnceForTheSameDueTime()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("schedule-advance");
        try
        {
            var clock = new ManualClock(DateTimeOffset.Parse("2026-11-03T08:00:00Z"));
            var store = new SqliteAgentScheduleStore(path, clock);
            var record = await store.UpsertAsync(
                new AgentScheduleDefinition("daily-report", "0 9 * * *", "report", "{}"), ct);
            var dueAt = record.NextRunAtUtc;
            var nextDay = DateTimeOffset.Parse("2026-11-04T09:00:00Z");

            Assert.That(await store.TryAdvanceAsync("daily-report", dueAt, nextDay, dueAt, ct), Is.True,
                "The first trigger could not advance the schedule.");
            Assert.That(await store.TryAdvanceAsync("daily-report", dueAt, nextDay, dueAt, ct), Is.False,
                "A second trigger for the same due time advanced the schedule again.");

            var after = await store.GetAsync("daily-report", ct);
            Assert.That(after!.NextRunAtUtc, Is.EqualTo(nextDay));
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Test]
    public async Task Schedule_SurvivesStoreRecreationAndCanBeRemoved()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("schedule-persist");
        try
        {
            var clock = new ManualClock(DateTimeOffset.Parse("2026-11-03T08:00:00Z"));
            await new SqliteAgentScheduleStore(path, clock)
                .UpsertAsync(new AgentScheduleDefinition("daily-report", "0 9 * * *", "report", "{}"), ct);

            var reopened = new SqliteAgentScheduleStore(path, clock);
            var found = await reopened.GetAsync("daily-report", ct);
            Assert.That(found, Is.Not.Null, "The schedule did not survive reopening the database.");
            Assert.That(found!.Definition.CronExpression, Is.EqualTo("0 9 * * *"));

            Assert.That(await reopened.RemoveAsync("daily-report", ct), Is.True);
            Assert.That(await reopened.GetAsync("daily-report", ct), Is.Null, "A removed schedule is still stored.");
        }
        finally
        {
            TryDelete(path);
        }
    }
}
