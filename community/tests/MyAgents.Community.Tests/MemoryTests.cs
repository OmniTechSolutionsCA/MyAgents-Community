using System.Globalization;
using MyAgents.Core.Memory;
using MyAgents.Memory;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class MemoryTests
{
    [Test]
    public void BM25Index_indexes_documents_and_ranks_by_relevance()
    {
        var index = new BM25Index();
        index.AddOrUpdate("doc1", "The quick brown fox jumps over the lazy dog");
        index.AddOrUpdate("doc2", "Brown foxes are known to jump over dogs in the wild");
        index.AddOrUpdate("doc3", "Unrelated document about cats and birds");

        Assert.That(index.DocumentCount, Is.EqualTo(3));

        var hits = index.Search("brown fox jumps", maxResults: 10);
        Assert.That(hits, Has.Count.GreaterThanOrEqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(hits[0].DocId, Is.EqualTo("doc1"));
            Assert.That(hits[1].DocId, Is.EqualTo("doc2"));
            Assert.That(hits.Any(h => h.DocId == "doc3"), Is.False);
        });

        // Removal
        Assert.That(index.Remove("doc1"), Is.True);
        Assert.That(index.DocumentCount, Is.EqualTo(2));
        var hitsAfterRemoval = index.Search("brown fox jumps", maxResults: 10);
        Assert.That(hitsAfterRemoval.Any(h => h.DocId == "doc1"), Is.False);

        index.Clear();
        Assert.That(index.DocumentCount, Is.Zero);
    }

    [Test]
    public async Task HybridMemoryRetriever_performs_sparse_search_and_metadata_filtering()
    {
        var store = new InMemoryMemoryStore();
        await store.SetAsync(new MemoryEntry(
            Key: "mem1",
            Namespace: "user-ns",
            Content: "Authentication service configuration and API keys",
            Metadata: new Dictionary<string, string> { ["env"] = "production" }));

        await store.SetAsync(new MemoryEntry(
            Key: "mem2",
            Namespace: "user-ns",
            Content: "Authentication service setup for development environment",
            Metadata: new Dictionary<string, string> { ["env"] = "development" }));

        var retriever = new HybridMemoryRetriever(store);

        // Search with metadata filter for production only
        var query = new HybridMemoryQuery(
            QueryText: "authentication service",
            MaxResults: 5,
            MetadataFilters: new Dictionary<string, string> { ["env"] = "production" });

        var results = await retriever.SearchHybridAsync("user-ns", query);

        Assert.Multiple(() =>
        {
            Assert.That(results, Has.Count.EqualTo(1));
            Assert.That(results[0].Entry.Key, Is.EqualTo("mem1"));
            Assert.That(results[0].FusedScore, Is.GreaterThan(0));
        });
    }

    [Test]
    public async Task EpisodicMemoryStore_saves_recalls_and_consolidates_episodes()
    {
        var store = new InMemoryMemoryStore();
        var retriever = new HybridMemoryRetriever(store);
        var episodicStore = new EpisodicMemoryStore(store, retriever, "test-episodes");

        var pastTime = DateTimeOffset.UtcNow.AddDays(-10);
        var ep1 = new EpisodicMemoryEntry(
            EpisodeId: "ep-1",
            SessionId: "session-abc",
            Summary: "Discussed database migration to PostgreSQL",
            KeyFacts: ["database: PostgreSQL", "migration: planned"],
            Entities: ["PostgreSQL", "Database"],
            Timestamp: pastTime,
            Salience: 0.9);

        var ep2 = new EpisodicMemoryEntry(
            EpisodeId: "ep-2",
            SessionId: "session-abc",
            Summary: "Finalized schema and indexing for PostgreSQL",
            KeyFacts: ["schema: completed", "indexes: added"],
            Entities: ["PostgreSQL", "Schema"],
            Timestamp: pastTime.AddHours(2),
            Salience: 0.85);

        await episodicStore.SaveEpisodeAsync(ep1);
        await episodicStore.SaveEpisodeAsync(ep2);

        // Recall episodes
        var recallQuery = new EpisodicRecallQuery(
            Query: "PostgreSQL database migration",
            SessionIdFilter: "session-abc",
            MinSalience: 0.8);

        var recalled = await episodicStore.RecallEpisodesAsync(recallQuery);
        Assert.That(recalled, Has.Count.GreaterThanOrEqualTo(1));

        // Consolidate episodes older than 5 days
        await episodicStore.ConsolidateEpisodesAsync("session-abc", olderThan: TimeSpan.FromDays(5));

        var remainingEpisodes = await episodicStore.GetSessionEpisodesAsync("session-abc");
        Assert.Multiple(() =>
        {
            // The two granular episodes were merged into 1 consolidated episode
            Assert.That(remainingEpisodes, Has.Count.EqualTo(1));
            Assert.That(remainingEpisodes[0].EpisodeId, Does.StartWith("consolidated-"));
            Assert.That(remainingEpisodes[0].KeyFacts, Does.Contain("database: PostgreSQL"));
            Assert.That(remainingEpisodes[0].KeyFacts, Does.Contain("schema: completed"));
            Assert.That(remainingEpisodes[0].Entities, Does.Contain("PostgreSQL"));
        });
    }

    [Test]
    public async Task EpisodicMemoryStore_reads_salience_with_invariant_culture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            var store = new InMemoryMemoryStore();
            var retriever = new HybridMemoryRetriever(store);
            var episodicStore = new EpisodicMemoryStore(store, retriever, "culture-episodes");

            await episodicStore.SaveEpisodeAsync(new EpisodicMemoryEntry(
                EpisodeId: "ep-culture",
                SessionId: "session-culture",
                Summary: "Diskussion über Datenbankmigration",
                KeyFacts: [],
                Entities: [],
                Timestamp: DateTimeOffset.UtcNow,
                Salience: 0.5));

            var episodes = await episodicStore.GetSessionEpisodesAsync("session-culture");
            Assert.That(episodes, Has.Count.EqualTo(1));
            Assert.That(episodes[0].Salience, Is.EqualTo(0.5));

            var recalled = await episodicStore.RecallEpisodesAsync(new EpisodicRecallQuery(
                Query: "Datenbankmigration",
                SessionIdFilter: "session-culture",
                MinSalience: 0.4));
            Assert.That(recalled, Has.Count.EqualTo(1));
            Assert.That(recalled[0].Salience, Is.EqualTo(0.5));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Test]
    public async Task EpisodicMemoryStore_round_trips_summary_and_caller_metadata()
    {
        var store = new InMemoryMemoryStore();
        var episodicStore = new EpisodicMemoryStore(store, new HybridMemoryRetriever(store), "roundtrip-episodes");

        await episodicStore.SaveEpisodeAsync(new EpisodicMemoryEntry(
            EpisodeId: "e1",
            SessionId: "s",
            Summary: "The user prefers tea.",
            KeyFacts: ["likes tea"],
            Entities: ["tea"],
            Timestamp: DateTimeOffset.UtcNow,
            Metadata: new Dictionary<string, string> { ["source"] = "chat" }));

        var episodes = await episodicStore.GetSessionEpisodesAsync("s");

        Assert.That(episodes, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(episodes[0].Summary, Is.EqualTo("The user prefers tea."));
            Assert.That(episodes[0].KeyFacts, Is.EqualTo(new[] { "likes tea" }));
            Assert.That(episodes[0].Entities, Is.EqualTo(new[] { "tea" }));
            Assert.That(episodes[0].Metadata, Is.Not.Null);
            Assert.That(episodes[0].Metadata!["source"], Is.EqualTo("chat"));
        });
    }

    [Test]
    public async Task EpisodicMemoryStore_reserved_metadata_cannot_be_overwritten_by_caller()
    {
        var store = new InMemoryMemoryStore();
        var episodicStore = new EpisodicMemoryStore(store, new HybridMemoryRetriever(store), "reserved-episodes");

        await episodicStore.SaveEpisodeAsync(new EpisodicMemoryEntry(
            EpisodeId: "e2",
            SessionId: "real-session",
            Summary: "Summary text",
            KeyFacts: [],
            Entities: [],
            Timestamp: DateTimeOffset.UtcNow,
            Salience: 0.25,
            Metadata: new Dictionary<string, string>
            {
                ["session_id"] = "spoofed",
                ["salience"] = "9",
                ["summary"] = "spoofed summary",
                ["timestamp"] = "not-a-timestamp",
                ["custom"] = "kept",
            }));

        var episodes = await episodicStore.GetSessionEpisodesAsync("real-session");

        Assert.That(episodes, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(episodes[0].SessionId, Is.EqualTo("real-session"));
            Assert.That(episodes[0].Salience, Is.EqualTo(0.25));
            Assert.That(episodes[0].Summary, Is.EqualTo("Summary text"));
            Assert.That(episodes[0].Metadata!["custom"], Is.EqualTo("kept"));
            Assert.That(episodes[0].Metadata!.ContainsKey("salience"), Is.False);
            Assert.That(episodes[0].Metadata!.ContainsKey("session_id"), Is.False);
        });
    }

    [Test]
    public async Task EpisodicMemoryStore_consolidation_keeps_original_summaries_and_reads_back_metadata()
    {
        var store = new InMemoryMemoryStore();
        var episodicStore = new EpisodicMemoryStore(store, new HybridMemoryRetriever(store), "consolidate-episodes");
        var old = DateTimeOffset.UtcNow.AddDays(-10);

        await episodicStore.SaveEpisodeAsync(new EpisodicMemoryEntry(
            "c1", "sess", "First summary", ["f1"], ["E1"], old, Salience: 0.4));
        await episodicStore.SaveEpisodeAsync(new EpisodicMemoryEntry(
            "c2", "sess", "Second summary", ["f2"], ["E2"], old.AddHours(1), Salience: 0.8));

        await episodicStore.ConsolidateEpisodesAsync("sess", olderThan: TimeSpan.FromDays(5));

        var episodes = await episodicStore.GetSessionEpisodesAsync("sess");

        Assert.That(episodes, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(episodes[0].Summary, Does.Contain("First summary"));
            Assert.That(episodes[0].Summary, Does.Contain("Second summary"));
            Assert.That(episodes[0].Summary, Does.Not.Contain("Facts:"));
            Assert.That(episodes[0].Metadata, Is.Not.Null);
            Assert.That(episodes[0].Metadata!["consolidated_count"], Is.EqualTo("2"));
        });
    }

    [Test]
    public async Task EpisodicMemoryStore_legacy_entry_without_summary_metadata_falls_back_to_content()
    {
        var store = new InMemoryMemoryStore();
        var now = DateTimeOffset.UtcNow;
        await store.SetAsync(new MemoryEntry(
            Key: "legacy",
            Namespace: "legacy-episodes",
            Content: "Old summary\nFacts: f1\nEntities: e1",
            Metadata: new Dictionary<string, string>
            {
                ["session_id"] = "legacy-session",
                ["key_facts"] = "[\"f1\"]",
                ["entities"] = "[\"e1\"]",
                ["salience"] = "0.5",
                ["timestamp"] = now.ToString("O"),
            },
            CreatedAt: now));

        var episodicStore = new EpisodicMemoryStore(store, new HybridMemoryRetriever(store), "legacy-episodes");
        var episodes = await episodicStore.GetSessionEpisodesAsync("legacy-session");

        Assert.That(episodes, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(episodes[0].Summary, Is.EqualTo("Old summary\nFacts: f1\nEntities: e1"));
            Assert.That(episodes[0].Salience, Is.EqualTo(0.5));
            Assert.That(episodes[0].Metadata, Is.Null);
        });
    }

    [Test]
    public async Task HybridMemoryRetriever_returns_empty_when_MaxResults_is_zero()
    {
        var store = new InMemoryMemoryStore();
        await store.SetAsync(new MemoryEntry("mem-1", "zero-ns", "otter facts"));
        var retriever = new HybridMemoryRetriever(store);

        var zero = await retriever.SearchHybridAsync("zero-ns", new HybridMemoryQuery("otter", MaxResults: 0));
        var zeroViaSearch = await retriever.SearchAsync("zero-ns", new MemoryQuery(Text: "otter", MaxResults: 0));
        var one = await retriever.SearchHybridAsync("zero-ns", new HybridMemoryQuery("otter", MaxResults: 1));

        Assert.Multiple(() =>
        {
            Assert.That(zero, Is.Empty);
            Assert.That(zeroViaSearch, Is.Empty);
            Assert.That(one, Has.Count.EqualTo(1));
            Assert.That(one[0].Entry.Key, Is.EqualTo("mem-1"));
        });
    }

    [Test]
    public async Task EpisodicMemoryStore_recall_with_zero_MaxEpisodes_returns_empty()
    {
        var store = new InMemoryMemoryStore();
        var episodicStore = new EpisodicMemoryStore(store, new HybridMemoryRetriever(store), "zero-recall-episodes");
        await episodicStore.SaveEpisodeAsync(new EpisodicMemoryEntry(
            EpisodeId: "ep-zero",
            SessionId: "s",
            Summary: "otter",
            KeyFacts: [],
            Entities: ["otter"],
            Timestamp: DateTimeOffset.UtcNow));

        var recalled = await episodicStore.RecallEpisodesAsync(new EpisodicRecallQuery("otter", MaxEpisodes: 0));

        Assert.That(recalled, Is.Empty);
    }

    [Test]
    public async Task EpisodicMemoryStore_recall_with_SessionIdFilter_finds_matching_episode()
    {
        var store = new InMemoryMemoryStore();
        var episodicStore = new EpisodicMemoryStore(store, new HybridMemoryRetriever(store), "recall-session-filter");
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < 6; i++)
        {
            await episodicStore.SaveEpisodeAsync(new EpisodicMemoryEntry(
                EpisodeId: $"busy-{i}",
                SessionId: "busy",
                Summary: "otter otter otter",
                KeyFacts: [],
                Entities: [],
                Timestamp: now,
                Salience: 1.0));
        }

        await episodicStore.SaveEpisodeAsync(new EpisodicMemoryEntry(
            EpisodeId: "quiet-1",
            SessionId: "quiet",
            Summary: "A long quiet story that mentions an otter just once among many other words",
            KeyFacts: [],
            Entities: [],
            Timestamp: now,
            Salience: 1.0));

        var recalled = await episodicStore.RecallEpisodesAsync(new EpisodicRecallQuery(
            "otter",
            SessionIdFilter: "quiet",
            MaxEpisodes: 1));

        Assert.That(recalled, Has.Count.EqualTo(1));
        Assert.That(recalled[0].EpisodeId, Is.EqualTo("quiet-1"));
    }

    [Test]
    public async Task EpisodicMemoryStore_recall_widens_candidates_to_satisfy_MinSalience()
    {
        var store = new InMemoryMemoryStore();
        var episodicStore = new EpisodicMemoryStore(store, new HybridMemoryRetriever(store), "recall-salience-widen");
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < 6; i++)
        {
            await episodicStore.SaveEpisodeAsync(new EpisodicMemoryEntry(
                EpisodeId: $"low-{i}",
                SessionId: "s",
                Summary: "otter otter otter",
                KeyFacts: [],
                Entities: [],
                Timestamp: now,
                Salience: 0.2));
        }

        await episodicStore.SaveEpisodeAsync(new EpisodicMemoryEntry(
            EpisodeId: "high-1",
            SessionId: "s",
            Summary: "otter and then a great many other unrelated words to keep the density low",
            KeyFacts: [],
            Entities: [],
            Timestamp: now,
            Salience: 0.9));

        var recalled = await episodicStore.RecallEpisodesAsync(new EpisodicRecallQuery(
            "otter",
            MinSalience: 0.5,
            MaxEpisodes: 1));

        Assert.That(recalled, Has.Count.EqualTo(1));
        Assert.That(recalled[0].EpisodeId, Is.EqualTo("high-1"));
    }

    [Test]
    public async Task EpisodicMemoryStore_recall_widens_candidates_to_satisfy_MaxAge()
    {
        var store = new InMemoryMemoryStore();
        var episodicStore = new EpisodicMemoryStore(store, new HybridMemoryRetriever(store), "recall-age-widen");
        var now = DateTimeOffset.UtcNow;
        var old = now.AddDays(-30);

        for (var i = 0; i < 6; i++)
        {
            await episodicStore.SaveEpisodeAsync(new EpisodicMemoryEntry(
                EpisodeId: $"old-{i}",
                SessionId: "s",
                Summary: "otter otter otter",
                KeyFacts: [],
                Entities: [],
                Timestamp: old,
                Salience: 1.0));
        }

        await episodicStore.SaveEpisodeAsync(new EpisodicMemoryEntry(
            EpisodeId: "new-1",
            SessionId: "s",
            Summary: "otter and then a great many other unrelated words to keep the density low",
            KeyFacts: [],
            Entities: [],
            Timestamp: now,
            Salience: 1.0));

        var recalled = await episodicStore.RecallEpisodesAsync(new EpisodicRecallQuery(
            "otter",
            MaxAge: TimeSpan.FromDays(7),
            MaxEpisodes: 1));

        Assert.That(recalled, Has.Count.EqualTo(1));
        Assert.That(recalled[0].EpisodeId, Is.EqualTo("new-1"));
    }
}
