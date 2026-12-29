using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using MyAgents.Runtime.Workers.Sqlite;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class DurableSchedulingTests
{
    private string _tempDir = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"myagents-sched-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    [Test]
    public void CronSchedule_evaluates_standard_5_field_utc_expressions_and_rejects_invalid()
    {
        var every15 = CronSchedule.Parse("*/15 * * * *");
        var start = new DateTimeOffset(2026, 6, 1, 10, 7, 30, TimeSpan.Zero);
        Assert.That(every15.GetNextOccurrenceUtc(start),
            Is.EqualTo(new DateTimeOffset(2026, 6, 1, 10, 15, 0, TimeSpan.Zero)));

        var leapDay = CronSchedule.Parse("0 0 29 2 *");
        var afterLeap = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.That(leapDay.GetNextOccurrenceUtc(afterLeap),
            Is.EqualTo(new DateTimeOffset(2028, 2, 29, 0, 0, 0, TimeSpan.Zero)));

        Assert.That(CronSchedule.TryParse("invalid cron", out _), Is.False);
        Assert.That(CronSchedule.TryParse("60 * * * *", out _), Is.False);
    }

    [Test]
    public async Task SqliteAgentScheduleStore_supports_upsert_pause_resume_and_remove()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var dbPath = Path.Combine(_tempDir, "lifecycle.db");
        var store = new SqliteAgentScheduleStore(dbPath, clock);

        var def = new AgentScheduleDefinition(
            ScheduleId: "hourly-report",
            CronExpression: "0 * * * *",
            HandlerId: "report-handler",
            InputJson: """{"type":"hourly"}""",
            ScopeKey: "tenant-a");

        var created = await store.UpsertAsync(def);
        Assert.Multiple(() =>
        {
            Assert.That(created.Status, Is.EqualTo(AgentScheduleStatus.Active));
            Assert.That(created.NextRunAtUtc, Is.EqualTo(new DateTimeOffset(2026, 6, 1, 11, 0, 0, TimeSpan.Zero)));
        });

        Assert.That(await store.PauseAsync("hourly-report"), Is.True);
        clock.Advance(TimeSpan.FromHours(2)); // 12:00 UTC
        var dueWhilePaused = await store.ListDueAsync(clock.GetUtcNow());
        Assert.That(dueWhilePaused, Is.Empty);

        Assert.That(await store.ResumeAsync("hourly-report"), Is.True);
        var resumed = await store.GetAsync("hourly-report");
        Assert.Multiple(() =>
        {
            Assert.That(resumed?.Status, Is.EqualTo(AgentScheduleStatus.Active));
            Assert.That(resumed?.NextRunAtUtc, Is.EqualTo(new DateTimeOffset(2026, 6, 1, 13, 0, 0, TimeSpan.Zero)));
        });

        Assert.That(await store.RemoveAsync("hourly-report"), Is.True);
        Assert.That(await store.GetAsync("hourly-report"), Is.Null);
    }

    [Test]
    public async Task SqliteAgentScheduleStore_rejects_scope_change_on_upsert()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var dbPath = Path.Combine(_tempDir, "scope-ownership.db");
        var store = new SqliteAgentScheduleStore(dbPath, clock);

        await store.UpsertAsync(new AgentScheduleDefinition(
            ScheduleId: "scoped-job",
            CronExpression: "0 * * * *",
            HandlerId: "owner-handler",
            InputJson: "{}",
            ScopeKey: "tenant-a"));

        Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await store.UpsertAsync(new AgentScheduleDefinition(
                ScheduleId: "scoped-job",
                CronExpression: "* * * * *",
                HandlerId: "other-handler",
                InputJson: "{\"owner\":\"tenant-b\"}",
                ScopeKey: "tenant-b")));

        Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await store.UpsertAsync(new AgentScheduleDefinition(
                ScheduleId: "scoped-job",
                CronExpression: "* * * * *",
                HandlerId: "unscoped-handler",
                InputJson: "{}",
                ScopeKey: null)));

        var stored = await store.GetAsync("scoped-job");
        Assert.Multiple(() =>
        {
            Assert.That(stored?.Definition.ScopeKey, Is.EqualTo("tenant-a"));
            Assert.That(stored?.Definition.HandlerId, Is.EqualTo("owner-handler"));
            Assert.That(stored?.Definition.CronExpression, Is.EqualTo("0 * * * *"));
        });

        // Same-scope updates still work.
        var updated = await store.UpsertAsync(new AgentScheduleDefinition(
            ScheduleId: "scoped-job",
            CronExpression: "15 * * * *",
            HandlerId: "updated-handler",
            InputJson: "{\"v\":2}",
            ScopeKey: "tenant-a"));
        Assert.That(updated.Definition.HandlerId, Is.EqualTo("updated-handler"));

        // Null-to-null unscoped updates remain allowed, but transitioning null <-> scoped is rejected.
        await store.UpsertAsync(new AgentScheduleDefinition(
            ScheduleId: "unscoped-job",
            CronExpression: "0 * * * *",
            HandlerId: "legacy-handler",
            InputJson: "{}",
            ScopeKey: null));
        Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await store.UpsertAsync(new AgentScheduleDefinition(
                ScheduleId: "unscoped-job",
                CronExpression: "* * * * *",
                HandlerId: "tenant-handler",
                InputJson: "{}",
                ScopeKey: "tenant-a")));
        var unscoped = await store.UpsertAsync(new AgentScheduleDefinition(
            ScheduleId: "unscoped-job",
            CronExpression: "*/5 * * * *",
            HandlerId: "legacy-handler-2",
            InputJson: "{\"v\":2}",
            ScopeKey: null));
        Assert.Multiple(() =>
        {
            Assert.That(unscoped.Definition.ScopeKey, Is.Null);
            Assert.That(unscoped.Definition.HandlerId, Is.EqualTo("legacy-handler-2"));
        });
    }

    [Test]
    public async Task Two_concurrent_scheduler_instances_submit_at_most_one_run_per_occurrence()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var dbPath = Path.Combine(_tempDir, "concurrent.db");
        var backend = new SqliteAgentRunBackend(dbPath, clock);
        var store = new SqliteAgentScheduleStore(dbPath, clock);

        await store.UpsertAsync(new AgentScheduleDefinition(
            ScheduleId: "sync-job",
            CronExpression: "*/15 * * * *",
            HandlerId: "sync-handler",
            InputJson: "{}",
            ScopeKey: "global"));

        var options = Options.Create(new AgentRunSchedulerOptions());
        var schedulerA = new AgentRunSchedulerService(store, backend, options, NullLogger<AgentRunSchedulerService>.Instance, clock);
        var schedulerB = new AgentRunSchedulerService(store, backend, options, NullLogger<AgentRunSchedulerService>.Instance, clock);

        // Advance to 10:15 UTC (first occurrence is due)
        clock.Advance(TimeSpan.FromMinutes(15));

        await Task.WhenAll(
            schedulerA.TickAsync(CancellationToken.None).AsTask(),
            schedulerB.TickAsync(CancellationToken.None).AsTask());

        var firstLease = await backend.ClaimAsync("worker-1", TimeSpan.FromMinutes(1));
        var secondLease = await backend.ClaimAsync("worker-2", TimeSpan.FromMinutes(1));

        Assert.Multiple(() =>
        {
            Assert.That(firstLease, Is.Not.Null, "Exactly one durable run should have been submitted.");
            Assert.That(firstLease!.Request.HandlerId, Is.EqualTo("sync-handler"));
            Assert.That(firstLease.Request.IdempotencyKey, Is.EqualTo("schedule:sync-job:20260601T1015Z"));
            Assert.That(secondLease, Is.Null, "No duplicate run may be submitted by the second scheduler.");
        });
    }

    [TestCase(MissedOccurrencePolicy.Skip, 0)]
    [TestCase(MissedOccurrencePolicy.CatchUpOne, 1)]
    [TestCase(MissedOccurrencePolicy.CatchUpAll, 3)]
    public async Task Missed_occurrence_policy_behaves_deterministically_after_restart(
        MissedOccurrencePolicy policy,
        int expectedSubmittedRuns)
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var dbPath = Path.Combine(_tempDir, $"missed-{policy}.db");
        var backend = new SqliteAgentRunBackend(dbPath, clock);
        var store = new SqliteAgentScheduleStore(dbPath, clock);

        await store.UpsertAsync(new AgentScheduleDefinition(
            ScheduleId: $"job-{policy}",
            CronExpression: "0 * * * *",
            HandlerId: "missed-handler",
            InputJson: "{}",
            MissedPolicy: policy));

        // Simulate 3 hours 10 minutes of downtime (missed 11:00, 12:00, 13:00; now is 13:10 UTC)
        clock.Advance(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(10));

        // Fresh scheduler instance simulating process restart
        var restartedScheduler = new AgentRunSchedulerService(
            new SqliteAgentScheduleStore(dbPath, clock),
            new SqliteAgentRunBackend(dbPath, clock),
            Options.Create(new AgentRunSchedulerOptions { GraceWindow = TimeSpan.FromMinutes(1) }),
            NullLogger<AgentRunSchedulerService>.Instance,
            clock);

        await restartedScheduler.TickAsync(CancellationToken.None);

        var claimed = new List<AgentRunLease>();
        while (await backend.ClaimAsync("worker-1", TimeSpan.FromMinutes(1)) is { } lease)
        {
            claimed.Add(lease);
        }

        var updated = await store.GetAsync($"job-{policy}");
        Assert.Multiple(() =>
        {
            Assert.That(claimed, Has.Count.EqualTo(expectedSubmittedRuns));
            Assert.That(updated?.NextRunAtUtc, Is.EqualTo(new DateTimeOffset(2026, 6, 1, 14, 0, 0, TimeSpan.Zero)));
            Assert.That(
                updated?.LastTriggeredAtUtc,
                Is.EqualTo(policy == MissedOccurrencePolicy.Skip
                    ? (DateTimeOffset?)null
                    : new DateTimeOffset(2026, 6, 1, 13, 0, 0, TimeSpan.Zero)));
        });
    }

    [Test]
    public async Task Skip_policy_preserves_null_last_triggered_when_first_occurrence_is_skipped()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var dbPath = Path.Combine(_tempDir, "skip-null.db");
        var backend = new SqliteAgentRunBackend(dbPath, clock);
        var store = new SqliteAgentScheduleStore(dbPath, clock);

        await store.UpsertAsync(new AgentScheduleDefinition(
            "skip-null",
            "0 * * * *",
            "handler",
            "{}",
            MissedPolicy: MissedOccurrencePolicy.Skip));

        var scheduler = new AgentRunSchedulerService(
            store,
            backend,
            Options.Create(new AgentRunSchedulerOptions { GraceWindow = TimeSpan.FromMinutes(1) }),
            NullLogger<AgentRunSchedulerService>.Instance,
            clock);

        clock.Advance(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(10));
        var submitted = await scheduler.TickAsync(CancellationToken.None);
        var record = await store.GetAsync("skip-null");

        Assert.Multiple(() =>
        {
            Assert.That(submitted, Is.Zero);
            Assert.That(record!.NextRunAtUtc, Is.EqualTo(new DateTimeOffset(2026, 6, 1, 14, 0, 0, TimeSpan.Zero)));
            Assert.That(record.LastTriggeredAtUtc, Is.Null);
        });
    }

    [Test]
    public async Task Skip_policy_preserves_previous_genuine_last_triggered_on_a_later_skip()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var dbPath = Path.Combine(_tempDir, "skip-preserve.db");
        var backend = new SqliteAgentRunBackend(dbPath, clock);
        var store = new SqliteAgentScheduleStore(dbPath, clock);

        await store.UpsertAsync(new AgentScheduleDefinition(
            "skip-preserve",
            "0 * * * *",
            "handler",
            "{}",
            MissedPolicy: MissedOccurrencePolicy.Skip));

        var scheduler = new AgentRunSchedulerService(
            store,
            backend,
            Options.Create(new AgentRunSchedulerOptions { GraceWindow = TimeSpan.FromMinutes(1) }),
            NullLogger<AgentRunSchedulerService>.Instance,
            clock);

        clock.Advance(TimeSpan.FromHours(1));
        Assert.That(await scheduler.TickAsync(CancellationToken.None), Is.EqualTo(1));
        var fired = await store.GetAsync("skip-preserve");
        Assert.That(
            fired!.LastTriggeredAtUtc,
            Is.EqualTo(new DateTimeOffset(2026, 6, 1, 11, 0, 0, TimeSpan.Zero)));

        clock.Advance(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(10));
        Assert.That(await scheduler.TickAsync(CancellationToken.None), Is.Zero);
        var skipped = await store.GetAsync("skip-preserve");

        Assert.Multiple(() =>
        {
            Assert.That(skipped!.NextRunAtUtc, Is.EqualTo(new DateTimeOffset(2026, 6, 1, 15, 0, 0, TimeSpan.Zero)));
            Assert.That(
                skipped.LastTriggeredAtUtc,
                Is.EqualTo(new DateTimeOffset(2026, 6, 1, 11, 0, 0, TimeSpan.Zero)));
        });
    }

    [Test]
    public async Task Sqlite_schedule_store_TryAdvanceAsync_persists_null_for_min_value_and_timestamp()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var dbPath = Path.Combine(_tempDir, "advance-nullable.db");
        var store = new SqliteAgentScheduleStore(dbPath, clock);

        var created = await store.UpsertAsync(new AgentScheduleDefinition(
            "advance-nullable",
            "0 * * * *",
            "handler",
            "{}"));

        var firstNext = created.NextRunAtUtc.AddHours(1);
        var advancedWithNull = await store.TryAdvanceAsync(
            "advance-nullable",
            created.NextRunAtUtc,
            firstNext,
            lastTriggeredAtUtc: DateTimeOffset.MinValue);
        var nullRecord = await store.GetAsync("advance-nullable");

        var triggeredAt = new DateTimeOffset(2026, 6, 1, 11, 0, 0, TimeSpan.Zero);
        var secondNext = firstNext.AddHours(1);
        var advancedWithTimestamp = await store.TryAdvanceAsync(
            "advance-nullable",
            firstNext,
            secondNext,
            triggeredAt);
        var timestampRecord = await store.GetAsync("advance-nullable");

        Assert.Multiple(() =>
        {
            Assert.That(advancedWithNull, Is.True);
            Assert.That(nullRecord!.NextRunAtUtc, Is.EqualTo(firstNext));
            Assert.That(nullRecord.LastTriggeredAtUtc, Is.Null);
            Assert.That(advancedWithTimestamp, Is.True);
            Assert.That(timestampRecord!.NextRunAtUtc, Is.EqualTo(secondNext));
            Assert.That(timestampRecord.LastTriggeredAtUtc, Is.EqualTo(triggeredAt));
        });
    }

    [TestCase("en-US")]
    [TestCase("th-TH")]
    [TestCase("ar-SA")]
    [TestCase("ja-JP")]
    public void Scheduler_occurrence_idempotency_key_is_culture_invariant(string cultureName)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            var occurrence = new DateTimeOffset(2026, 6, 1, 10, 15, 0, TimeSpan.Zero);

            var key = AgentRunSchedulerService.CreateOccurrenceIdempotencyKey("sync-job", occurrence);

            Assert.That(key, Is.EqualTo("schedule:sync-job:20260601T1015Z"));
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Test]
    public void Scheduler_occurrence_idempotency_key_normalizes_offsets_and_distinguishes_occurrences()
    {
        var utc = new DateTimeOffset(2026, 6, 1, 10, 15, 0, TimeSpan.Zero);
        var equivalentOffset = new DateTimeOffset(2026, 6, 1, 15, 45, 0, TimeSpan.FromHours(5.5));
        var nextMinute = utc.AddMinutes(1);

        var utcKey = AgentRunSchedulerService.CreateOccurrenceIdempotencyKey("sync-job", utc);

        Assert.Multiple(() =>
        {
            Assert.That(
                AgentRunSchedulerService.CreateOccurrenceIdempotencyKey("sync-job", equivalentOffset),
                Is.EqualTo(utcKey));
            Assert.That(
                AgentRunSchedulerService.CreateOccurrenceIdempotencyKey("sync-job", nextMinute),
                Is.Not.EqualTo(utcKey));
        });
    }

    [Test]
    public async Task Scheduler_restart_deduplicates_existing_canonical_occurrence_under_changed_culture()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var dbPath = Path.Combine(_tempDir, "culture-restart.db");
        var backend = new SqliteAgentRunBackend(dbPath, clock);
        var store = new SqliteAgentScheduleStore(dbPath, clock);

        await store.UpsertAsync(new AgentScheduleDefinition(
            ScheduleId: "sync-job",
            CronExpression: "*/15 * * * *",
            HandlerId: "sync-handler",
            InputJson: "{}",
            ScopeKey: "global"));
        clock.Advance(TimeSpan.FromMinutes(15));

        const string canonicalKey = "schedule:sync-job:20260601T1015Z";
        var existing = await backend.SubmitAsync(new AgentRunRequest(
            "sync-handler",
            "{}",
            IdempotencyKey: canonicalKey,
            ScopeKey: "global"));
        Assert.That(existing.WasDeduplicated, Is.False);

        var previousCulture = CultureInfo.CurrentCulture;
        var submitted = -1;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("th-TH");
            var scheduler = new AgentRunSchedulerService(
                store,
                backend,
                Options.Create(new AgentRunSchedulerOptions()),
                NullLogger<AgentRunSchedulerService>.Instance,
                clock);

            submitted = await scheduler.TickAsync(CancellationToken.None);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }

        var firstLease = await backend.ClaimAsync("worker-1", TimeSpan.FromMinutes(1));
        var secondLease = await backend.ClaimAsync("worker-2", TimeSpan.FromMinutes(1));

        Assert.Multiple(() =>
        {
            Assert.That(submitted, Is.Zero);
            Assert.That(firstLease, Is.Not.Null);
            Assert.That(firstLease!.Request.IdempotencyKey, Is.EqualTo(canonicalKey));
            Assert.That(secondLease, Is.Null);
        });
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
