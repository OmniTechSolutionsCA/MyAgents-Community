using Microsoft.Extensions.AI;
using CommunityToolkit.VectorData.InMemory;
using MyAgents.Core.Memory;
using MyAgents.Memory;

namespace MyAgents.Tests;

/// <summary>
/// Memory retention (age and count trimming, summaries), the caching embedding generator, and the
/// Microsoft.Extensions.VectorData memory store over the Community Toolkit in-memory vector store.
/// Embeddings come from a deterministic fake, so no model is involved.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class RetentionEmbeddingCacheAndVectorDataUnitTests
{
    /// <summary>
    /// Deterministic embedder: each word adds 1 to a dimension picked by a stable hash of the word. Records every
    /// batch it is asked for. Optionally returns a fixed wrong count, or a vector offset per model id.
    /// </summary>
    private sealed class FakeEmbedder(int dimensions = 16) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public List<string[]> Calls { get; } = [];
        public int? ForcedCount { get; init; }
        public bool Disposed { get; private set; }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var batch = values.ToArray();
            Calls.Add(batch);
            var result = new GeneratedEmbeddings<Embedding<float>>();
            var count = ForcedCount ?? batch.Length;
            for (var i = 0; i < count; i++)
            {
                result.Add(new Embedding<float>(Vectorize(i < batch.Length ? batch[i] : "", options?.ModelId)));
            }

            return Task.FromResult(result);
        }

        private float[] Vectorize(string text, string? modelId)
        {
            var vector = new float[dimensions];
            foreach (var word in text.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                vector[StableHash(word) % dimensions] += 1;
            }

            if (modelId is not null)
            {
                vector[StableHash(modelId) % dimensions] += 100;
            }

            return vector;
        }

        private static int StableHash(string s)
        {
            unchecked
            {
                var h = 17;
                foreach (var c in s) h = h * 31 + c;
                return h & 0x7fffffff;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() => Disposed = true;
    }

    // ================================================================ MemoryRetentionService

    private sealed class RecordingSummarizer : IMemorySummaryGenerator
    {
        public List<IReadOnlyList<MemoryEntry>> Calls { get; } = [];

        public ValueTask<string> GenerateAsync(string ns, IReadOnlyList<MemoryEntry> entries, CancellationToken cancellationToken = default)
        {
            Calls.Add(entries);
            return ValueTask.FromResult($"summary of {entries.Count}");
        }
    }

    private const string Ns = "retention";

    /// <summary>Seeds entries e0..e(n-1); e0 is the oldest, each one minute apart, the newest one minute ago.</summary>
    private static async Task<InMemoryMemoryStore> SeedAsync(int count, DateTimeOffset? newest = null)
    {
        var store = new InMemoryMemoryStore();
        var top = newest ?? DateTimeOffset.UtcNow.AddMinutes(-1);
        for (var i = 0; i < count; i++)
        {
            await store.SetAsync(new MemoryEntry($"e{i}", Ns, $"entry {i}", CreatedAt: top.AddMinutes(-(count - 1 - i))));
        }

        return store;
    }

    private static async Task<string[]> KeysAsync(IMemoryStore store, string ns = Ns) =>
        (await store.SearchAsync(ns, maxResults: int.MaxValue)).Select(e => e.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();

    [Test]
    public async Task Retention_KeepsTheNewestMaxEntries_AndDeletesTheRest()
    {
        var store = await SeedAsync(5);

        var result = await new MemoryRetentionService(store).ApplyAsync(Ns, new MemoryRetentionPolicy(MaxEntries: 2));

        Assert.That(await KeysAsync(store), Is.EqualTo(new[] { "e3", "e4" }));
        Assert.That(result.DeletedCount, Is.EqualTo(3));
        Assert.That(result.SummarizedCount, Is.EqualTo(3));
        Assert.That(result.SummaryEntry, Is.Null);
    }

    [Test]
    public async Task Retention_UnderTheLimit_DeletesNothing()
    {
        var store = await SeedAsync(3);

        var result = await new MemoryRetentionService(store).ApplyAsync(Ns, new MemoryRetentionPolicy(MaxEntries: 3));

        Assert.That(result.DeletedCount, Is.Zero);
        Assert.That(await KeysAsync(store), Has.Length.EqualTo(3));
    }

    [Test]
    public async Task Retention_MaxAge_DeletesOnlyOlderEntries()
    {
        var store = new InMemoryMemoryStore();
        var now = DateTimeOffset.UtcNow;
        await store.SetAsync(new MemoryEntry("old", Ns, "old", CreatedAt: now.AddDays(-10)));
        await store.SetAsync(new MemoryEntry("fresh", Ns, "fresh", CreatedAt: now.AddHours(-1)));
        await store.SetAsync(new MemoryEntry("undated", Ns, "undated"));

        var result = await new MemoryRetentionService(store).ApplyAsync(Ns, new MemoryRetentionPolicy(MaxAge: TimeSpan.FromDays(1)));

        var keys = await KeysAsync(store);
        TestContext.Out.WriteLine(string.Join(",", keys));
        Assert.That(keys, Does.Not.Contain("old"));
        Assert.That(keys, Does.Contain("fresh"));
        Assert.That(result.DeletedCount, Is.EqualTo(1));
        Assert.That(result.SummarizedCount, Is.Zero, "Expired entries are not counted as summarized.");
    }

    [Test]
    public async Task Retention_AgeAndCount_TogetherDeleteEachEntryOnce()
    {
        var store = await SeedAsync(6, newest: DateTimeOffset.UtcNow.AddMinutes(-1));
        await store.SetAsync(new MemoryEntry("ancient", Ns, "ancient", CreatedAt: DateTimeOffset.UtcNow.AddDays(-30)));

        var result = await new MemoryRetentionService(store).ApplyAsync(Ns, new MemoryRetentionPolicy(MaxEntries: 4, MaxAge: TimeSpan.FromDays(1)));

        Assert.That(await KeysAsync(store), Is.EqualTo(new[] { "e2", "e3", "e4", "e5" }));
        Assert.That(result.DeletedCount, Is.EqualTo(3));
    }

    [Test]
    public async Task Retention_Summary_IsWrittenFromTheNewestTrimmedEntries()
    {
        var store = await SeedAsync(6);
        var summarizer = new RecordingSummarizer();
        var policy = new MemoryRetentionPolicy(MaxEntries: 2, SummarizeTrimmedEntries: true, SummaryKeyPrefix: "digest", SummarySourceCount: 3);

        var result = await new MemoryRetentionService(store, summarizer).ApplyAsync(Ns, policy);

        Assert.That(summarizer.Calls.Single().Select(e => e.Key), Is.EqualTo(new[] { "e3", "e2", "e1" }));
        var summary = result.SummaryEntry!;
        Assert.That(summary.Key, Does.StartWith("digest-"));
        Assert.That(summary.Content, Is.EqualTo("summary of 3"));
        Assert.That(summary.Metadata!["kind"], Is.EqualTo("summary"));
        Assert.That(summary.Metadata["sourceCount"], Is.EqualTo("3"));
        Assert.That(await store.GetAsync(Ns, summary.Key), Is.Not.Null, "The summary was not stored.");
        Assert.That(result.SummarizedCount, Is.EqualTo(4));
    }

    [Test]
    public async Task Retention_Summary_NeedsTheFlagAGeneratorAndTrimmedEntries()
    {
        var summarizer = new RecordingSummarizer();

        var flagOff = await new MemoryRetentionService(await SeedAsync(3), summarizer).ApplyAsync(Ns, new MemoryRetentionPolicy(MaxEntries: 1));
        var noGenerator = await new MemoryRetentionService(await SeedAsync(3)).ApplyAsync(Ns, new MemoryRetentionPolicy(MaxEntries: 1, SummarizeTrimmedEntries: true));
        var nothingTrimmed = await new MemoryRetentionService(await SeedAsync(3), summarizer).ApplyAsync(Ns, new MemoryRetentionPolicy(MaxEntries: 5, SummarizeTrimmedEntries: true));

        Assert.That(flagOff.SummaryEntry, Is.Null);
        Assert.That(noGenerator.SummaryEntry, Is.Null);
        Assert.That(nothingTrimmed.SummaryEntry, Is.Null);
        Assert.That(summarizer.Calls, Is.Empty);
    }

    [Test]
    public async Task Retention_OnlyTouchesTheGivenNamespace()
    {
        var store = await SeedAsync(3);
        await store.SetAsync(new MemoryEntry("other", "elsewhere", "other", CreatedAt: DateTimeOffset.UtcNow.AddDays(-99)));

        await new MemoryRetentionService(store).ApplyAsync(Ns, new MemoryRetentionPolicy(MaxEntries: 0, MaxAge: TimeSpan.FromMinutes(1)));

        Assert.That(await KeysAsync(store), Is.Empty);
        Assert.That(await KeysAsync(store, "elsewhere"), Is.EqualTo(new[] { "other" }));
    }

    [Test]
    public async Task Retention_TrimmedEntries_LeaveTheLexicalIndex_AndTheSummaryJoinsIt()
    {
        var store = new InMemoryMemoryStore();
        using var retriever = new HybridMemoryRetriever(store);
        var ingestor = new DefaultDocumentIngestor(store, hybridRetriever: retriever);
        await ingestor.IngestAsync(Ns, new IngestDocument("kb://old", "walrus tusks grow long"));
        await Task.Delay(20);
        await ingestor.IngestAsync(Ns, new IngestDocument("kb://new", "penguins huddle together"));
        var policy = new MemoryRetentionPolicy(MaxEntries: 1, SummarizeTrimmedEntries: true);

        await new MemoryRetentionService(store, new FixedSummary("summary mentions narwhal"), retriever).ApplyAsync(Ns, policy);

        var walrus = await retriever.SearchHybridAsync(Ns, new HybridMemoryQuery("walrus", MaxResults: 5));
        var narwhal = await retriever.SearchHybridAsync(Ns, new HybridMemoryQuery("narwhal", MaxResults: 5));
        Assert.That(walrus, Is.Empty, "A trimmed entry is still found by lexical search.");
        Assert.That(narwhal, Is.Not.Empty, "The summary is not in the lexical index.");
    }

    private sealed class FixedSummary(string text) : IMemorySummaryGenerator
    {
        public ValueTask<string> GenerateAsync(string ns, IReadOnlyList<MemoryEntry> entries, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(text);
    }

    [Test]
    public async Task Retention_EmptyNamespace_DoesNothing()
    {
        var result = await new MemoryRetentionService(new InMemoryMemoryStore()).ApplyAsync(Ns, new MemoryRetentionPolicy(MaxEntries: 0));

        Assert.That(result.DeletedCount, Is.Zero);
        Assert.That(result.SummaryEntry, Is.Null);
    }

    [Test]
    public async Task Retention_InvalidArguments_AreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => _ = new MemoryRetentionService(null!));
        var service = new MemoryRetentionService(new InMemoryMemoryStore());
        await Assert.ThatAsync(async () => await service.ApplyAsync(" ", new MemoryRetentionPolicy()), Throws.InstanceOf<ArgumentException>());
        await Assert.ThatAsync(async () => await service.ApplyAsync(Ns, null!), Throws.InstanceOf<ArgumentNullException>());
    }

    /// <summary>
    /// A negative MaxEntries is meaningless. Records what happens: it should be rejected, or at least not delete
    /// every entry.
    /// </summary>
    [Test]
    public async Task Retention_NegativeMaxEntries_IsRejectedOrDeletesNothing()
    {
        var store = await SeedAsync(3);
        Exception? error = null;
        try
        {
            await new MemoryRetentionService(store).ApplyAsync(Ns, new MemoryRetentionPolicy(MaxEntries: -1));
        }
        catch (Exception ex)
        {
            error = ex;
        }

        var left = await KeysAsync(store);
        TestContext.Out.WriteLine($"error={error?.GetType().Name ?? "none"} remaining={left.Length}");
        Assert.That(error is ArgumentException || left.Length == 3, Is.True,
            $"MaxEntries -1 was accepted and left {left.Length} of 3 entries.");
    }

    // ================================================================ CachingEmbeddingGenerator

    [Test]
    public async Task Cache_RepeatedText_IsGeneratedOnce_AndReturnsTheSameEmbedding()
    {
        var inner = new FakeEmbedder();
        using var cache = new CachingEmbeddingGenerator(inner);

        var first = await cache.GenerateAsync(["otters swim"]);
        var second = await cache.GenerateAsync(["otters swim"]);

        Assert.That(inner.Calls, Has.Count.EqualTo(1));
        Assert.That(second[0], Is.SameAs(first[0]));
        Assert.That(cache.CacheMisses, Is.EqualTo(1));
        Assert.That(cache.CacheHits, Is.EqualTo(1));
        Assert.That(cache.CachedCount, Is.EqualTo(1));
    }

    [Test]
    public async Task Cache_MixedBatch_SendsOnlyNewDistinctTexts_AndKeepsInputOrder()
    {
        var inner = new FakeEmbedder();
        using var cache = new CachingEmbeddingGenerator(inner);
        var known = (await cache.GenerateAsync(["known"]))[0];

        var result = await cache.GenerateAsync(["new a", "known", "new a", "new b"]);

        Assert.That(inner.Calls[^1], Is.EqualTo(new[] { "new a", "new b" }));
        Assert.That(result, Has.Count.EqualTo(4));
        Assert.That(result[1], Is.SameAs(known));
        Assert.That(result[2], Is.SameAs(result[0]), "Duplicates in one batch should share one embedding.");
        Assert.That(result[3], Is.Not.SameAs(result[0]));
    }

    [Test]
    public async Task Cache_IsCaseAndWhitespaceSensitive()
    {
        var inner = new FakeEmbedder();
        using var cache = new CachingEmbeddingGenerator(inner);

        await cache.GenerateAsync(["Otters", "otters", "otters "]);

        Assert.That(inner.Calls.Single(), Has.Length.EqualTo(3));
    }

    [Test]
    public async Task Cache_EvictsTheOldestEntry_WhenFull()
    {
        var inner = new FakeEmbedder();
        using var cache = new CachingEmbeddingGenerator(inner, maxCacheEntries: 2);

        await cache.GenerateAsync(["a"]);
        await cache.GenerateAsync(["b"]);
        await cache.GenerateAsync(["c"]);
        Assert.That(cache.CachedCount, Is.EqualTo(2));

        await cache.GenerateAsync(["c"]);
        await cache.GenerateAsync(["a"]);

        Assert.That(inner.Calls.Select(c => c.Single()), Is.EqualTo(new[] { "a", "b", "c", "a" }));
    }

    [Test]
    public async Task Cache_Clear_ResetsEntriesAndCounters()
    {
        var inner = new FakeEmbedder();
        using var cache = new CachingEmbeddingGenerator(inner);
        await cache.GenerateAsync(["a", "a"]);

        cache.Clear();
        await cache.GenerateAsync(["a"]);

        Assert.That(inner.Calls, Has.Count.EqualTo(2));
        Assert.That(cache.CacheMisses, Is.EqualTo(1));
        Assert.That(cache.CacheHits, Is.Zero);
    }

    [Test]
    public async Task Cache_EmptyBatch_DoesNotCallTheInnerGenerator()
    {
        var inner = new FakeEmbedder();
        using var cache = new CachingEmbeddingGenerator(inner);

        var result = await cache.GenerateAsync([]);

        Assert.That(result, Is.Empty);
        Assert.That(inner.Calls, Is.Empty);
    }

    [Test]
    public async Task Cache_InnerReturningTheWrongCount_Throws_AndCachesNothing()
    {
        var inner = new FakeEmbedder { ForcedCount = 1 };
        using var cache = new CachingEmbeddingGenerator(inner);

        await Assert.ThatAsync(async () => await cache.GenerateAsync(["a", "b"]), Throws.InstanceOf<InvalidOperationException>());
        Assert.That(cache.CachedCount, Is.Zero);
    }

    [Test]
    public async Task Cache_InvalidArguments_AreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => _ = new CachingEmbeddingGenerator(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new CachingEmbeddingGenerator(new FakeEmbedder(), 0));
        using var cache = new CachingEmbeddingGenerator(new FakeEmbedder());
        await Assert.ThatAsync(async () => await cache.GenerateAsync(null!), Throws.InstanceOf<ArgumentNullException>());
    }

    [Test]
    public void Cache_GetService_ReturnsItselfOrTheInner_AndDisposeDisposesTheInner()
    {
        var inner = new FakeEmbedder();
        var cache = new CachingEmbeddingGenerator(inner);

        Assert.That(cache.GetService(typeof(CachingEmbeddingGenerator)), Is.SameAs(cache));
        Assert.That(cache.GetService(typeof(FakeEmbedder)), Is.SameAs(inner));
        cache.Dispose();
        Assert.That(inner.Disposed, Is.True);
    }

    [Test]
    public async Task Cache_ConcurrentCallers_GetConsistentResults()
    {
        var inner = new FakeEmbedder();
        using var cache = new CachingEmbeddingGenerator(inner, maxCacheEntries: 8);
        var texts = Enumerable.Range(0, 20).Select(i => $"text {i % 10}").ToArray();

        var results = await Task.WhenAll(texts.Select(t => Task.Run(() => cache.GenerateAsync([t]))));

        Assert.That(cache.CachedCount, Is.LessThanOrEqualTo(8));
        Assert.That(cache.CacheHits + cache.CacheMisses, Is.EqualTo(20));
        for (var i = 0; i < texts.Length; i++)
        {
            var expected = (await inner.GenerateAsync([texts[i]]))[0].Vector.ToArray();
            Assert.That(results[i][0].Vector.ToArray(), Is.EqualTo(expected));
        }
    }

    /// <summary>
    /// The cache key is the text alone. A request for a different model (options.ModelId) must not be answered
    /// with another model's cached vector.
    /// </summary>
    [Test]
    public async Task Cache_DifferentModelOptions_AreNotServedFromTheSameEntry()
    {
        var inner = new FakeEmbedder();
        using var cache = new CachingEmbeddingGenerator(inner);

        var small = await cache.GenerateAsync(["otters"], new EmbeddingGenerationOptions { ModelId = "model-a" });
        var large = await cache.GenerateAsync(["otters"], new EmbeddingGenerationOptions { ModelId = "model-b" });

        Assert.That(large[0].Vector.ToArray(), Is.Not.EqualTo(small[0].Vector.ToArray()),
            "model-b received model-a's cached embedding.");
    }

    // ================================================================ VectorDataMemoryStore

    private const int Dims = 16;

    private static VectorDataMemoryStore NewStore(FakeEmbedder embedder, InMemoryVectorStore? vectorStore = null) =>
        new(vectorStore ?? new InMemoryVectorStore(), embedder, "memories", Dims);

    [Test]
    public async Task Vector_SetThenGet_RoundTripsContentMetadataAndCreatedAt()
    {
        using var store = NewStore(new FakeEmbedder(Dims));
        var created = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var metadata = new Dictionary<string, string> { ["Source"] = "kb://x" };

        await store.SetAsync(new MemoryEntry("k", "ns", "otters use tools", metadata, created));
        var entry = await store.GetAsync("ns", "k");

        Assert.That(entry, Is.Not.Null);
        Assert.That(entry!.Content, Is.EqualTo("otters use tools"));
        Assert.That(entry.CreatedAt, Is.EqualTo(created));
        Assert.That(entry.Metadata!["source"], Is.EqualTo("kb://x"), "Metadata keys should read back ignoring case.");
    }

    [Test]
    public async Task Vector_Get_MissingKey_ReturnsNull()
    {
        using var store = NewStore(new FakeEmbedder(Dims));
        await store.SetAsync(new MemoryEntry("k", "ns", "x"));

        Assert.That(await store.GetAsync("ns", "missing"), Is.Null);
        Assert.That(await store.GetAsync("other", "k"), Is.Null);
    }

    [Test]
    public async Task Vector_Set_UnchangedContent_ReusesTheEmbedding_ChangedContentReembeds()
    {
        var embedder = new FakeEmbedder(Dims);
        using var store = NewStore(embedder);

        await store.SetAsync(new MemoryEntry("k", "ns", "otters"));
        await store.SetAsync(new MemoryEntry("k", "ns", "otters", new Dictionary<string, string> { ["v"] = "2" }));
        await store.SetAsync(new MemoryEntry("k", "ns", "walrus"));

        Assert.That(embedder.Calls.Select(c => c.Single()), Is.EqualTo(new[] { "otters", "walrus" }));
        Assert.That((await store.GetAsync("ns", "k"))!.Content, Is.EqualTo("walrus"));
    }

    [Test]
    public async Task Vector_SetBatch_EmbedsOnlyNewOrChangedEntries_InOneCall()
    {
        var embedder = new FakeEmbedder(Dims);
        using var store = NewStore(embedder);
        await store.SetAsync(new MemoryEntry("same", "ns", "unchanged text"));
        await store.SetAsync(new MemoryEntry("edit", "ns", "before"));
        embedder.Calls.Clear();

        await store.SetBatchAsync([
            new MemoryEntry("same", "ns", "unchanged text"),
            new MemoryEntry("edit", "ns", "after"),
            new MemoryEntry("new", "ns", "brand new"),
        ]);

        Assert.That(embedder.Calls.Single(), Is.EqualTo(new[] { "after", "brand new" }));
        Assert.That((await store.SearchAsync("ns", maxResults: 10)).Select(e => e.Key), Is.EquivalentTo(new[] { "same", "edit", "new" }));
    }

    [Test]
    public async Task Vector_SetBatch_EmptyIsANoOp_AndAWrongEmbeddingCountThrows()
    {
        var embedder = new FakeEmbedder(Dims);
        using var store = NewStore(embedder);
        await store.SetBatchAsync([]);
        Assert.That(embedder.Calls, Is.Empty);

        using var broken = NewStore(new FakeEmbedder(Dims) { ForcedCount = 1 });
        await Assert.ThatAsync(
            async () => await broken.SetBatchAsync([new MemoryEntry("a", "ns", "a"), new MemoryEntry("b", "ns", "b")]),
            Throws.InstanceOf<InvalidOperationException>());
    }

    [Test]
    public async Task Vector_Search_ByQuery_RanksTheClosestEntryFirst()
    {
        using var store = NewStore(new FakeEmbedder(Dims));
        await store.SetAsync(new MemoryEntry("otter", "ns", "otters crack shells with stones"));
        await store.SetAsync(new MemoryEntry("tax", "ns", "invoices are due monthly"));

        var hits = await store.VectorSearchAsync("ns", "otters shells stones", maxResults: 2);

        TestContext.Out.WriteLine(string.Join(", ", hits.Select(h => $"{h.Entry.Key}={h.Score:0.000}")));
        Assert.That(hits[0].Entry.Key, Is.EqualTo("otter"));
        Assert.That(hits[0].Score, Is.GreaterThan(hits.Count > 1 ? hits[1].Score : 0f));
        Assert.That(hits[0].Score, Is.LessThanOrEqualTo(1.0001f), "Cosine scores of normalized vectors should not exceed 1.");
    }

    [Test]
    public async Task Vector_Search_IsScopedToTheNamespace()
    {
        using var store = NewStore(new FakeEmbedder(Dims));
        await store.SetAsync(new MemoryEntry("mine", "a", "otters"));
        await store.SetAsync(new MemoryEntry("theirs", "b", "otters"));

        var hits = await store.VectorSearchAsync("a", "otters", maxResults: 10);
        var listed = await store.SearchAsync("a", maxResults: 10);

        Assert.That(hits.Select(h => h.Entry.Key), Is.EqualTo(new[] { "mine" }));
        Assert.That(listed.Select(e => e.Key), Is.EqualTo(new[] { "mine" }));
    }

    [Test]
    public async Task Vector_Search_MinScoreAndMetadataFilters_Apply()
    {
        using var store = NewStore(new FakeEmbedder(Dims));
        await store.SetAsync(new MemoryEntry("en", "ns", "otters swim", new Dictionary<string, string> { ["lang"] = "en" }));
        await store.SetAsync(new MemoryEntry("fr", "ns", "otters swim fast", new Dictionary<string, string> { ["lang"] = "fr" }));
        await store.SetAsync(new MemoryEntry("none", "ns", "otters"));
        await store.SetAsync(new MemoryEntry("far", "ns", "invoices monthly"));

        var filtered = await store.VectorSearchAsync("ns", "otters swim", 10, metadataFilters: new Dictionary<string, string> { ["LANG"] = "EN" });
        var strict = await store.VectorSearchAsync("ns", "otters swim", 10, minScore: 0.99f);

        Assert.That(filtered.Select(h => h.Entry.Key), Is.EqualTo(new[] { "en" }), "Filter should match keys and values ignoring case.");
        Assert.That(strict.Select(h => h.Entry.Key), Does.Not.Contain("far"));
        Assert.That(strict.All(h => h.Score >= 0.99f), Is.True);
    }

    [Test]
    public async Task Vector_Search_MaxResults_IsHonoured()
    {
        using var store = NewStore(new FakeEmbedder(Dims));
        for (var i = 0; i < 6; i++)
        {
            await store.SetAsync(new MemoryEntry($"k{i}", "ns", $"otters {i}"));
        }

        Assert.That(await store.VectorSearchAsync("ns", "otters", maxResults: 3), Has.Count.EqualTo(3));
        Assert.That(await store.SearchAsync("ns", maxResults: 4), Has.Count.EqualTo(4));
        Assert.That(await store.SearchAsync("ns", "otters", maxResults: 2), Has.Count.EqualTo(2));
    }

    [Test]
    public async Task Vector_DeleteAndClear_RemoveEntries_AndNotifySubscribers()
    {
        using var store = NewStore(new FakeEmbedder(Dims));
        var events = new List<MemoryStoreChangedEvent>();
        using var subscription = store.Subscribe(events.Add);
        await store.SetAsync(new MemoryEntry("a", "ns", "a"));
        await store.SetAsync(new MemoryEntry("b", "ns", "b"));
        await store.SetAsync(new MemoryEntry("keep", "other", "keep"));

        await store.DeleteAsync("ns", "a");
        Assert.That(await store.GetAsync("ns", "a"), Is.Null);
        await store.ClearAsync("ns");

        Assert.That(await store.SearchAsync("ns", maxResults: 10), Is.Empty);
        Assert.That(await store.GetAsync("other", "keep"), Is.Not.Null, "Clear removed another namespace's entry.");
        Assert.That(events.Select(e => e.Kind), Is.EqualTo(new[]
        {
            MemoryStoreChangeKind.Set, MemoryStoreChangeKind.Set, MemoryStoreChangeKind.Set,
            MemoryStoreChangeKind.Delete, MemoryStoreChangeKind.Clear,
        }));
    }

    [Test]
    public async Task Vector_UnsubscribedListener_StopsReceivingEvents()
    {
        using var store = NewStore(new FakeEmbedder(Dims));
        var events = new List<MemoryStoreChangedEvent>();
        var subscription = store.Subscribe(events.Add);
        await store.SetAsync(new MemoryEntry("a", "ns", "a"));

        subscription.Dispose();
        subscription.Dispose();
        await store.SetAsync(new MemoryEntry("b", "ns", "b"));

        Assert.That(events, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Vector_ClearAndDelete_OnEmptyOrMissing_DoNotThrow()
    {
        using var store = NewStore(new FakeEmbedder(Dims));

        await store.DeleteAsync("ns", "missing");
        await store.ClearAsync("never-used");

        Assert.That(await store.SearchAsync("never-used"), Is.Empty);
    }

    [Test]
    public async Task Vector_ASecondStoreOnTheSameCollection_SeesTheData()
    {
        var shared = new InMemoryVectorStore();
        using var first = NewStore(new FakeEmbedder(Dims), shared);
        await first.SetAsync(new MemoryEntry("k", "ns", "otters"));

        using var second = NewStore(new FakeEmbedder(Dims), shared);

        Assert.That((await second.GetAsync("ns", "k"))?.Content, Is.EqualTo("otters"));
        await second.ClearAsync("ns");
        Assert.That(await first.GetAsync("ns", "k"), Is.Null, "Clear from a fresh store left entries it had not tracked.");
    }

    /// <summary>
    /// Record ids are "{namespace}|{key}", so a '|' in either part can make two different entries share one id.
    /// </summary>
    [Test]
    [Ignore("Defect #120: record ids '{ns}|{key}' collide when either part contains '|'.")]
    public async Task Vector_NamespaceAndKeyContainingTheSeparator_DoNotCollide()
    {
        using var store = NewStore(new FakeEmbedder(Dims));

        await store.SetAsync(new MemoryEntry("b|c", "a", "first"));
        await store.SetAsync(new MemoryEntry("c", "a|b", "second"));

        var first = await store.GetAsync("a", "b|c");
        TestContext.Out.WriteLine($"a / b|c -> {first?.Namespace ?? "<null>"} / {first?.Key ?? "<null>"} / {first?.Content ?? "<null>"}");
        Assert.That(first?.Content, Is.EqualTo("first"), "Writing ('a|b', 'c') overwrote ('a', 'b|c').");
    }

    [Test]
    [Ignore("Defect #120: record ids '{ns}|{key}' collide when either part contains '|'.")]
    public async Task Vector_NamespaceAndKeyContainingTheSeparator_BothEntriesRemainDistinct()
    {
        using var store = NewStore(new FakeEmbedder(Dims));

        await store.SetAsync(new MemoryEntry("b|c", "a", "first"));
        await store.SetAsync(new MemoryEntry("c", "a|b", "second"));

        var first = await store.GetAsync("a", "b|c");
        var second = await store.GetAsync("a|b", "c");

        Assert.That(first?.Content, Is.EqualTo("first"));
        Assert.That(second?.Content, Is.EqualTo("second"));
    }

    [Test]
    public async Task Vector_InvalidArguments_AreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => _ = new VectorDataMemoryStore((InMemoryVectorStore)null!, new FakeEmbedder()));
        Assert.Throws<ArgumentNullException>(() => _ = new VectorDataMemoryStore(new InMemoryVectorStore(), null!));
        Assert.Throws(Is.InstanceOf<ArgumentException>(), () => _ = new VectorDataMemoryStore(new InMemoryVectorStore(), new FakeEmbedder(), " "));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new VectorDataMemoryStore(new InMemoryVectorStore(), new FakeEmbedder(), "c", 0));

        using var store = NewStore(new FakeEmbedder(Dims));
        await Assert.ThatAsync(async () => await store.SetAsync(new MemoryEntry(" ", "ns", "x")), Throws.InstanceOf<ArgumentException>());
        await Assert.ThatAsync(async () => await store.SetAsync(new MemoryEntry("k", " ", "x")), Throws.InstanceOf<ArgumentException>());
        await Assert.ThatAsync(async () => await store.GetAsync("ns", " "), Throws.InstanceOf<ArgumentException>());
        await Assert.ThatAsync(async () => await store.VectorSearchAsync("ns", " "), Throws.InstanceOf<ArgumentException>());
        await Assert.ThatAsync(async () => await store.ClearAsync(" "), Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public void Record_FromAndToMemoryEntry_RoundTrips_AndDefaultsCreatedAt()
    {
        var entry = new MemoryEntry("k", "ns", "c", new Dictionary<string, string> { ["a"] = "1" });

        var before = DateTimeOffset.UtcNow;
        var record = VectorDataMemoryRecord.FromMemoryEntry(entry, new float[] { 1, 0 });
        var back = record.ToMemoryEntry();

        Assert.That(back.Key, Is.EqualTo("k"));
        Assert.That(back.Namespace, Is.EqualTo("ns"));
        Assert.That(back.Metadata!["A"], Is.EqualTo("1"));
        Assert.That(back.CreatedAt, Is.GreaterThanOrEqualTo(before.AddSeconds(-1)));
        Assert.That(VectorDataMemoryRecord.FromMemoryEntry(new MemoryEntry("k", "ns", "c"), default).MetadataJson, Is.Null);
        Assert.Throws<ArgumentNullException>(() => VectorDataMemoryRecord.FromMemoryEntry(null!, default));
    }

    [Test]
    public void Record_BadCreatedAtOrEmptyMetadata_ReadBackAsNull()
    {
        var record = new VectorDataMemoryRecord { Key = "k", Namespace = "ns", Content = "c", CreatedAtIso = "not a date", MetadataJson = " " };

        var entry = record.ToMemoryEntry();

        Assert.That(entry.CreatedAt, Is.Null);
        Assert.That(entry.Metadata, Is.Null);
    }
}
