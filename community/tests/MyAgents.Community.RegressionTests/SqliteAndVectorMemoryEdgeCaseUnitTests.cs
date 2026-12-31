using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Core.Memory;
using MyAgents.Memory;
using MyAgents.Memory.Sqlite;

namespace MyAgents.Tests;

/// <summary>
/// Positive, negative and edge-case tests for the in-process <see cref="VectorMemoryStore"/> and the durable
/// <see cref="SqliteMemoryStore"/>. Behaviour both promise through <see cref="IVectorMemoryStore"/> runs against both.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
[NonParallelizable]
public sealed class SqliteAndVectorMemoryEdgeCaseUnitTests
{
    private const string Vector = "vector";
    private const string Sqlite = "sqlite";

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
        var p = Path.Combine(Path.GetTempPath(), $"myagents_mem_{Guid.NewGuid():N}.db");
        _paths.Add(p);
        return p;
    }

    private IVectorMemoryStore Store(string kind, CountingEmbedder? embedder = null, string? path = null)
    {
        embedder ??= new CountingEmbedder();
        if (kind == Vector) return new VectorMemoryStore(embedder);
        var s = new SqliteMemoryStore(path ?? NewPath(), embedder);
        _disposables.Add(s);
        return s;
    }

    private SqliteMemoryStore Sql(string path, CountingEmbedder? embedder = null)
    {
        var s = new SqliteMemoryStore(path, embedder);
        _disposables.Add(s);
        return s;
    }

    private static MemoryEntry E(string key, string content, string ns = "facts", IReadOnlyDictionary<string, string>? meta = null, DateTimeOffset? at = null) =>
        new(key, ns, content, meta, at);

    // ======================= shared contract (both stores) =======================

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task SetGet_RoundTripsContentMetadataAndCreatedAt(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        var at = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        await s.SetAsync(E("k", "otter facts", meta: new Dictionary<string, string> { ["source"] = "web" }, at: at), ct);

        var got = await s.GetAsync("facts", "k", ct);
        Assert.That(got, Is.Not.Null);
        Assert.That(got!.Content, Is.EqualTo("otter facts"));
        Assert.That(got.Metadata!["source"], Is.EqualTo("web"));
        Assert.That(got.CreatedAt, Is.EqualTo(at));
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task Set_WithoutCreatedAt_StampsNow(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        await s.SetAsync(E("k", "x"), ct);
        Assert.That((await s.GetAsync("facts", "k", ct))!.CreatedAt, Is.GreaterThan(before));
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task Set_Overwrite_ReplacesContent(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        await s.SetAsync(E("k", "first"), ct);
        await s.SetAsync(E("k", "second"), ct);
        Assert.That((await s.GetAsync("facts", "k", ct))!.Content, Is.EqualTo("second"));
        Assert.That(await s.SearchAsync("facts", null, 10, ct), Has.Count.EqualTo(1));
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task Namespaces_AreCaseInsensitive_KeysAreCaseSensitive(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        await s.SetAsync(E("Key", "upper", ns: "Facts"), ct);
        await s.SetAsync(E("key", "lower", ns: "facts"), ct);

        Assert.That((await s.GetAsync("FACTS", "Key", ct))!.Content, Is.EqualTo("upper"));
        Assert.That((await s.GetAsync("facts", "key", ct))!.Content, Is.EqualTo("lower"));
        Assert.That(await s.GetAsync("facts", "KEY", ct), Is.Null);
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task Namespaces_AreIsolated(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        await s.SetAsync(E("k", "a", ns: "one"), ct);
        await s.SetAsync(E("k", "b", ns: "two"), ct);
        await s.ClearAsync("one", ct);
        Assert.That(await s.GetAsync("one", "k", ct), Is.Null);
        Assert.That((await s.GetAsync("two", "k", ct))!.Content, Is.EqualTo("b"));
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task InvalidArguments_AreRejected(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await s.SetAsync(null!, ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.SetAsync(E(" ", "x"), ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.SetAsync(E("k", "x", ns: ""), ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.GetAsync("", "k", ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.GetAsync("facts", " ", ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.DeleteAsync("facts", "", ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.ClearAsync(" ", ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.SearchAsync("", null, 10, ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.VectorSearchAsync("facts", " ", 5, 0, null, ct));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await s.SetBatchAsync(null!, ct));
        await Task.CompletedTask;
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task Missing_GetDeleteSearch_AreQuietNoOps(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        Assert.That(await s.GetAsync("nowhere", "k", ct), Is.Null);
        await s.DeleteAsync("nowhere", "k", ct);
        await s.ClearAsync("nowhere", ct);
        Assert.That(await s.SearchAsync("nowhere", null, 10, ct), Is.Empty);
        Assert.That(await s.VectorSearchAsync("nowhere", "otter", 5, 0, null, ct), Is.Empty);
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task VectorSearch_RanksByCosineAndHonoursMaxAndMinScore(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        await s.SetAsync(E("both", "otter tool"), ct);
        await s.SetAsync(E("otter", "otter"), ct);
        await s.SetAsync(E("none", "invoice"), ct);

        var all = await s.VectorSearchAsync("facts", "otter", 10, 0f, null, ct);
        Assert.That(all.Select(r => r.Entry.Key), Is.EqualTo(new[] { "otter", "both", "none" }));
        Assert.That(all[0].Score, Is.EqualTo(1f).Within(1e-5));
        Assert.That(all[1].Score, Is.EqualTo(1f / MathF.Sqrt(2)).Within(1e-5));
        Assert.That(all[2].Score, Is.EqualTo(0f).Within(1e-5));

        Assert.That((await s.VectorSearchAsync("facts", "otter", 1, 0f, null, ct)).Single().Entry.Key, Is.EqualTo("otter"));
        Assert.That((await s.VectorSearchAsync("facts", "otter", 10, 0.5f, null, ct)).Select(r => r.Entry.Key),
            Is.EqualTo(new[] { "otter", "both" }));
        Assert.That(await s.VectorSearchAsync("facts", "otter", 10, 1.01f, null, ct), Is.Empty);
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task VectorSearch_IsScaleInvariant(string kind)
    {
        // Embeddings are normalized, so a scaled vector scores the same as the unit vector.
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind, new CountingEmbedder(scale: 7f));
        await s.SetAsync(E("k", "weather paris"), ct);
        var r = await s.VectorSearchAsync("facts", "weather paris", 1, 0f, null, ct);
        Assert.That(r.Single().Score, Is.EqualTo(1f).Within(1e-5));
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task VectorSearch_ZeroMaxResults_ReturnsEmpty(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        await s.SetAsync(E("k", "otter"), ct);
        var r = await s.VectorSearchAsync("facts", "otter", 0, 0f, null, ct);
        Assert.That(r, Is.Empty);
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task Search_ZeroMaxResults_ReturnsEmpty(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        await s.SetAsync(E("a", "otter"), ct);
        await s.SetAsync(E("b", "tool"), ct);
        Assert.That(await s.SearchAsync("facts", null, 0, ct), Is.Empty);
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task VectorSearch_MetadataFilters_AreAppliedBeforeTopK(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        await s.SetAsync(E("best", "otter", meta: new Dictionary<string, string> { ["source"] = "web" }), ct);
        await s.SetAsync(E("ok", "otter tool", meta: new Dictionary<string, string> { ["source"] = "book" }), ct);
        await s.SetAsync(E("bare", "otter"), ct);

        var r = await s.VectorSearchAsync("facts", "otter", 1, 0f, new Dictionary<string, string> { ["source"] = "BOOK" }, ct);
        Assert.That(r.Single().Entry.Key, Is.EqualTo("ok"), "The filter must run before top-1 selection, and values match case-insensitively.");

        var none = await s.VectorSearchAsync("facts", "otter", 5, 0f, new Dictionary<string, string> { ["missing"] = "x" }, ct);
        Assert.That(none, Is.Empty);
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    [Ignore("Defect #151: metadata filter keys are not case-insensitive")]
    public async Task VectorSearch_MetadataFilterKeys_AreCaseInsensitive(string kind)
    {
        // The contract says "case-insensitive metadata filters". The entry's metadata uses an ordinary
        // (case-sensitive) dictionary, as most callers would write it.
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        await s.SetAsync(E("k", "otter", meta: new Dictionary<string, string> { ["source"] = "web" }), ct);
        var r = await s.VectorSearchAsync("facts", "otter", 5, 0f, new Dictionary<string, string> { ["Source"] = "web" }, ct);
        Assert.That(r.Select(x => x.Entry.Key), Is.EqualTo(new[] { "k" }));
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    [Ignore("Defect #151: metadata filter keys are not case-insensitive")]
    public async Task VectorSearch_MetadataFilterKeys_MultipleCaseVariantKeys_Match(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        await s.SetAsync(E("k", "otter", meta: new Dictionary<string, string> { ["source"] = "web", ["lang"] = "en" }), ct);

        var match = await s.VectorSearchAsync("facts", "otter", 5, 0f,
            new Dictionary<string, string> { ["Source"] = "WEB", ["LANG"] = "EN" }, ct);
        var wrongValue = await s.VectorSearchAsync("facts", "otter", 5, 0f,
            new Dictionary<string, string> { ["Source"] = "file" }, ct);

        Assert.That(match.Select(x => x.Entry.Key), Is.EqualTo(new[] { "k" }));
        Assert.That(wrongValue, Is.Empty);
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task Set_UnchangedContent_DoesNotReEmbed(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var emb = new CountingEmbedder();
        var s = Store(kind, emb);
        await s.SetAsync(E("k", "otter"), ct);
        await s.SetAsync(E("k", "otter", meta: new Dictionary<string, string> { ["v"] = "2" }), ct);
        Assert.That(emb.TextsEmbedded, Is.EqualTo(1));
        await s.SetAsync(E("k", "tool"), ct);
        Assert.That(emb.TextsEmbedded, Is.EqualTo(2));
        Assert.That((await s.VectorSearchAsync("facts", "tool", 1, 0.9f, null, ct)).Single().Entry.Key, Is.EqualTo("k"));
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task Set_EmbedderFailure_WritesNothing(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind, new CountingEmbedder(failOn: "poison"));
        await s.SetAsync(E("k", "otter"), ct);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await s.SetAsync(E("k", "poison"), ct));
        Assert.That((await s.GetAsync("facts", "k", ct))!.Content, Is.EqualTo("otter"));
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task SetBatch_EmbedsInOneCallAndSkipsUnchanged(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var emb = new CountingEmbedder();
        var s = Store(kind, emb);
        await s.SetAsync(E("a", "otter"), ct);
        var callsBefore = emb.Calls;

        await s.SetBatchAsync([E("a", "otter"), E("b", "tool"), E("c", "invoice", ns: "other")], ct);

        Assert.That(emb.Calls - callsBefore, Is.EqualTo(1));
        Assert.That(emb.TextsEmbedded, Is.EqualTo(3), "Unchanged 'a' was embedded again.");
        Assert.That((await s.GetAsync("other", "c", ct))!.Content, Is.EqualTo("invoice"));
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task SetBatch_EmptyIsANoOp(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var emb = new CountingEmbedder();
        var s = Store(kind, emb);
        await s.SetBatchAsync([], ct);
        Assert.That(emb.Calls, Is.Zero);
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task SetBatch_InvalidEntry_WritesNothing(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.SetBatchAsync([E("a", "otter"), E(" ", "tool")], ct));
        Assert.That(await s.GetAsync("facts", "a", ct), Is.Null);
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task SetBatch_EmbedderFailureOrCountMismatch_WritesNothing(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var failing = Store(kind, new CountingEmbedder(failOn: "poison"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await failing.SetBatchAsync([E("a", "otter"), E("b", "poison")], ct));
        Assert.That(await failing.GetAsync("facts", "a", ct), Is.Null);

        var shortReply = Store(kind, new CountingEmbedder(dropLast: true));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await shortReply.SetBatchAsync([E("a", "otter"), E("b", "tool")], ct));
        Assert.That(ex!.Message, Does.Contain("1 embeddings for a batch of 2"));
        Assert.That(await shortReply.GetAsync("facts", "a", ct), Is.Null);
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task SetBatch_DuplicateKeys_LastOneWins(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        await s.SetBatchAsync([E("k", "otter"), E("k", "tool")], ct);
        Assert.That((await s.GetAsync("facts", "k", ct))!.Content, Is.EqualTo("tool"));
        Assert.That((await s.VectorSearchAsync("facts", "tool", 5, 0.9f, null, ct)).Single().Entry.Key, Is.EqualTo("k"));
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task ChangeNotifications_ReportSetDeleteAndClear(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        var events = new List<MemoryStoreChangedEvent>();
        var sub = ((IMemoryStoreChangeNotifier)s).Subscribe(events.Add);

        await s.SetAsync(E("k", "otter"), ct);
        await s.DeleteAsync("facts", "k", ct);
        await s.DeleteAsync("facts", "k", ct); // already gone: no event
        await s.ClearAsync("facts", ct);
        sub.Dispose();
        sub.Dispose();
        await s.SetAsync(E("k2", "tool"), ct);

        Assert.That(events.Select(e => e.Kind), Is.EqualTo(new[] { MemoryStoreChangeKind.Set, MemoryStoreChangeKind.Delete, MemoryStoreChangeKind.Clear }));
        Assert.That(events[0].Entry!.Content, Is.EqualTo("otter"));
        Assert.That(events[1].Key, Is.EqualTo("k"));
        Assert.That(events[2].Key, Is.Null);
        Assert.Throws<ArgumentNullException>(() => ((IMemoryStoreChangeNotifier)s).Subscribe(null!));
    }

    [TestCase(Vector)]
    [TestCase(Sqlite)]
    public async Task Concurrent_Writes_AreAllKept(string kind)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Store(kind);
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => s.SetAsync(E("k" + i, "otter " + i), ct).AsTask()));
        Assert.That(await s.SearchAsync("facts", null, 100, ct), Has.Count.EqualTo(50));
    }

    // ======================= VectorMemoryStore only =======================

    [Test]
    public void Vector_NullEmbedder_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => _ = new VectorMemoryStore(null!));
        Assert.Throws<ArgumentNullException>(() => _ = new VectorMemoryFeature(null!));
    }

    [Test]
    public async Task Vector_SearchWithQuery_IsSemanticNotSubstring()
    {
        // Recorded behaviour: with a query, VectorMemoryStore.SearchAsync ranks by vector similarity,
        // so an entry that shares no words with the query can still be returned.
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = new VectorMemoryStore(new CountingEmbedder());
        await s.SetAsync(E("a", "otter"), ct);
        await s.SetAsync(E("b", "invoice"), ct);
        var r = await s.SearchAsync("facts", "otter", 10, ct);
        Assert.That(r[0].Key, Is.EqualTo("a"));
    }

    [Test]
    public async Task Vector_Snapshot_RoundTripsWithoutReEmbedding()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var at = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var src = new VectorMemoryStore(new CountingEmbedder());
        await src.SetAsync(E("a", "otter \"quoted\" ünïcode", meta: new Dictionary<string, string> { ["source"] = "web" }, at: at), ct);
        await src.SetAsync(E("b", "tool", ns: "other"), ct);

        using var ms = new MemoryStream();
        await src.SaveSnapshotAsync(ms, ct);
        ms.Position = 0;

        var emb = new CountingEmbedder();
        var dst = new VectorMemoryStore(emb);
        Assert.That(await dst.LoadSnapshotAsync(ms, ct), Is.EqualTo(2));
        Assert.That(emb.TextsEmbedded, Is.Zero);

        var a = await dst.GetAsync("facts", "a", ct);
        Assert.That(a!.Content, Is.EqualTo("otter \"quoted\" ünïcode"));
        Assert.That(a.Metadata!["SOURCE"], Is.EqualTo("web"));
        Assert.That(a.CreatedAt, Is.EqualTo(at));
        Assert.That((await dst.VectorSearchAsync("other", "tool", 1, 0.9f, null, ct)).Single().Entry.Key, Is.EqualTo("b"));
    }

    [Test]
    public async Task Vector_SnapshotFile_SavesAtomicallyAndMissingFileLoadsZero()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), "myagents_snap_" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "nested", "snap.json");
        try
        {
            var src = new VectorMemoryStore(new CountingEmbedder());
            await src.SetAsync(E("a", "otter"), ct);
            await src.SaveToFileAsync(file, ct);
            await src.SaveToFileAsync(file, ct); // overwrite
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(file)!), Has.Length.EqualTo(1), "A temp file was left behind.");

            var dst = new VectorMemoryStore(new CountingEmbedder());
            Assert.That(await dst.LoadFromFileAsync(file, ct), Is.EqualTo(1));
            Assert.That(await dst.LoadFromFileAsync(Path.Combine(dir, "absent.json"), ct), Is.Zero);
            await Assert.ThrowsAsync<ArgumentException>(async () => await dst.LoadFromFileAsync(" ", ct));
            await Assert.ThrowsAsync<ArgumentException>(async () => await dst.SaveToFileAsync("", ct));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [TestCase("{}", 0)]
    [TestCase("""{"entries":{}}""", 0)]
    [TestCase("""{"version":1,"entries":[]}""", 0)]
    [TestCase("""{"entries":[{"key":" ","namespace":"facts","content":"x","embedding":[1,0,0,0,0]}]}""", 0)]
    [TestCase("""{"entries":[{"key":"k","namespace":"facts","content":null,"embedding":[1,0,0,0,0]}]}""", 1)]
    public async Task Vector_LoadSnapshot_ToleratesEmptyAndSkipsBlankKeys(string json, int expected)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = new VectorMemoryStore(new CountingEmbedder());
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
        Assert.That(await s.LoadSnapshotAsync(ms, ct), Is.EqualTo(expected));
    }

    [Test]
    [Ignore("Defect #152: LoadSnapshotAsync leaves a partial import")]
    public async Task Vector_LoadSnapshot_MalformedEntry_LoadsNothing()
    {
        // The second entry has no embedding. A failed load should not leave the first entry half-imported.
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = new VectorMemoryStore(new CountingEmbedder());
        const string json = """{"entries":[{"key":"good","namespace":"facts","content":"otter","embedding":[1,0,0,0,0]},{"key":"bad","namespace":"facts","content":"x"}]}""";
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
        await Assert.CatchAsync(async () => await s.LoadSnapshotAsync(ms, ct));
        Assert.That(await s.GetAsync("facts", "good", ct), Is.Null, "A failed snapshot load left a partial import behind.");
    }

    [Test]
    [Ignore("Defect #152: LoadSnapshotAsync leaves a partial import")]
    public async Task Vector_LoadSnapshot_MalformedEntry_PreservesExistingEntries()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = new VectorMemoryStore(new CountingEmbedder());
        await s.SetAsync(E("existing", "keep me"), ct);
        const string json = """{"entries":[{"key":"good","namespace":"facts","content":"otter","embedding":[1,0,0,0,0]},{"key":"bad","namespace":"facts","content":"x"}]}""";
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));

        await Assert.CatchAsync(async () => await s.LoadSnapshotAsync(ms, ct));

        Assert.That((await s.GetAsync("facts", "existing", ct))!.Content, Is.EqualTo("keep me"));
        Assert.That(await s.GetAsync("facts", "good", ct), Is.Null);
        Assert.That(await s.GetAsync("facts", "bad", ct), Is.Null);
    }

    [Test]
    public async Task Vector_LoadSnapshot_ValidEntries_LoadsAll()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = new VectorMemoryStore(new CountingEmbedder());
        const string json = """{"entries":[{"key":"a","namespace":"facts","content":"first","embedding":[1,0,0,0,0]},{"key":"b","namespace":"facts","content":"second","embedding":[0,1,0,0,0]}]}""";
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var loaded = await s.LoadSnapshotAsync(ms, ct);

        Assert.That(loaded, Is.EqualTo(2));
        Assert.That((await s.GetAsync("facts", "a", ct))!.Content, Is.EqualTo("first"));
        Assert.That((await s.GetAsync("facts", "b", ct))!.Content, Is.EqualTo("second"));
    }

    [Test]
    public async Task Vector_Snapshot_NullStreams_Throw()
    {
        var s = new VectorMemoryStore(new CountingEmbedder());
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await s.SaveSnapshotAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await s.LoadSnapshotAsync(null!));
    }

    // ======================= SqliteMemoryStore only =======================

    [Test]
    public void Sqlite_BlankConnection_Throws()
    {
        Assert.Throws<ArgumentException>(() => _ = new SqliteMemoryStore(" "));
        Assert.Throws<ArgumentNullException>(() => _ = new SqliteMemoryStore(null!));
    }

    [TestCase(":memory:")]
    [TestCase("Data Source=:memory:")]
    public async Task Sqlite_InMemory_WorksAndEachStoreIsPrivate(string cs)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var a = Sql(cs);
        var b = Sql(cs);
        await a.SetAsync(E("k", "only in a"), ct);
        Assert.That((await a.GetAsync("facts", "k", ct))!.Content, Is.EqualTo("only in a"));
        Assert.That(await b.GetAsync("facts", "k", ct), Is.Null);
    }

    [Test]
    public async Task Sqlite_FilePathInMissingFolder_IsCreated()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), "myagents_dir_" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "sub", "m.db");
        _paths.Add(path);
        var s = Sql(path);
        await s.SetAsync(E("k", "x"), ct);
        Assert.That(File.Exists(path), Is.True);
        s.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    [Test]
    public async Task Sqlite_ConnectionString_IsUsedAsIs()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = NewPath();
        await Sql($"Data Source={path}").SetAsync(E("k", "via connection string"), ct);
        Assert.That((await Sql(path).GetAsync("facts", "k", ct))!.Content, Is.EqualTo("via connection string"));
    }

    [Test]
    public async Task Sqlite_Reopen_PreservesEverythingAndReusesStoredEmbeddings()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = NewPath();
        var at = new DateTimeOffset(2026, 5, 6, 7, 8, 9, 123, TimeSpan.FromHours(2));
        await Sql(path, new CountingEmbedder()).SetAsync(
            E("k", "otter 'quote' \"dq\" ünï", meta: new Dictionary<string, string> { ["Source"] = "web" }, at: at), ct);

        var emb = new CountingEmbedder();
        var reopened = Sql(path, emb);
        var got = await reopened.GetAsync("facts", "k", ct);
        Assert.That(got!.Content, Is.EqualTo("otter 'quote' \"dq\" ünï"));
        Assert.That(got.Metadata!["source"], Is.EqualTo("web"), "Reloaded metadata keys should be case-insensitive.");
        Assert.That(got.CreatedAt, Is.EqualTo(at));

        await reopened.SetAsync(E("k", "otter 'quote' \"dq\" ünï"), ct);
        Assert.That(emb.TextsEmbedded, Is.Zero, "An unchanged entry was re-embedded after reopening.");
        Assert.That((await reopened.VectorSearchAsync("facts", "otter", 1, 0.5f, null, ct)).Single().Entry.Key, Is.EqualTo("k"));
    }

    [Test]
    public async Task Sqlite_DeleteAndClear_Persist()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = NewPath();
        var s = Sql(path);
        await s.SetBatchAsync([E("a", "1"), E("b", "2"), E("c", "3", ns: "other")], ct);
        await s.DeleteAsync("facts", "a", ct);
        await s.ClearAsync("OTHER", ct);

        var r = Sql(path);
        Assert.That(await r.GetAsync("facts", "a", ct), Is.Null);
        Assert.That((await r.GetAsync("facts", "b", ct))!.Content, Is.EqualTo("2"));
        Assert.That(await r.GetAsync("other", "c", ct), Is.Null);
    }

    [Test]
    public async Task Sqlite_WithoutEmbedder_SearchIsSubstringOnContentAndVectorSearchIsEmpty()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = Sql(NewPath());
        await s.SetAsync(E("k1", "The Otter swims"), ct);
        await s.SetAsync(E("k2", "An invoice"), ct);

        Assert.That((await s.SearchAsync("facts", "otter", 10, ct)).Select(e => e.Key), Is.EqualTo(new[] { "k1" }));
        Assert.That(await s.SearchAsync("facts", "zebra", 10, ct), Is.Empty);
        Assert.That(await s.SearchAsync("facts", null, 10, ct), Has.Count.EqualTo(2));
        Assert.That(await s.VectorSearchAsync("facts", "otter", 5, 0, null, ct), Is.Empty);
    }

    [Test]
    public async Task Sqlite_EntriesStoredWithoutEmbedder_GetEmbeddedWhenReopenedWithOne()
    {
        // Recorded behaviour: entries written without an embedder have no vectors. After reopening with an
        // embedder they are invisible to vector search until they are written again.
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = NewPath();
        await Sql(path).SetAsync(E("k", "otter"), ct);

        var emb = new CountingEmbedder();
        var withEmb = Sql(path, emb);
        Assert.That(await withEmb.VectorSearchAsync("facts", "otter", 5, 0, null, ct), Is.Empty);

        await withEmb.SetAsync(E("k", "otter"), ct); // same content, but no stored vector: must embed
        Assert.That(emb.TextsEmbedded, Is.EqualTo(2)); // the query above + this write
        Assert.That((await withEmb.VectorSearchAsync("facts", "otter", 5, 0.9f, null, ct)).Single().Entry.Key, Is.EqualTo("k"));
    }

    [Test]
    public async Task Sqlite_EmbeddingDimensionChange_SkipsOldVectorsInsteadOfFailing()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = NewPath();
        await Sql(path, new CountingEmbedder()).SetAsync(E("old", "otter"), ct);
        var s = Sql(path, new CountingEmbedder(extraDims: 3));
        await s.SetAsync(E("new", "otter"), ct);
        var r = await s.VectorSearchAsync("facts", "otter", 5, 0, null, ct);
        Assert.That(r.Select(x => x.Entry.Key), Is.EqualTo(new[] { "new" }));
    }

    [Test]
    public async Task Sqlite_AfterDispose_OperationsThrow()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var s = new SqliteMemoryStore(NewPath());
        s.Dispose();
        s.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await s.SetAsync(E("k", "x"), ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await s.GetAsync("facts", "k", ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await s.SearchAsync("facts", null, 10, ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await s.VectorSearchAsync("facts", "x", 5, 0, null, ct));
        await Task.CompletedTask;
    }

    [Test]
    public async Task Sqlite_DI_RegistersOneInstanceForBothInterfacesAndUsesTheEmbedder()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = NewPath();
        var emb = new CountingEmbedder();
        var services = new ServiceCollection();
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(emb);
        services.AddSqliteMemoryStore(path);
        await using var sp = services.BuildServiceProvider();

        var mem = sp.GetRequiredService<IMemoryStore>();
        Assert.That(mem, Is.SameAs(sp.GetRequiredService<IVectorMemoryStore>()));
        Assert.That(mem, Is.SameAs(sp.GetRequiredService<SqliteMemoryStore>()));
        await mem.SetAsync(E("k", "otter"), ct);
        Assert.That(emb.TextsEmbedded, Is.EqualTo(1));

        Assert.Throws<ArgumentNullException>(() => SqliteMemoryServiceCollectionExtensions.AddSqliteMemoryStore(null!, path));
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddSqliteMemoryStore(" "));
    }

    // ======================= helpers =======================

    /// <summary>
    /// Embeds text as a 0/1 vector over a fixed vocabulary (optionally scaled or padded), counts calls,
    /// and can fail on a marker word or return one embedding too few.
    /// </summary>
    private sealed class CountingEmbedder(float scale = 1f, string? failOn = null, bool dropLast = false, int extraDims = 0)
        : IEmbeddingGenerator<string, Embedding<float>>
    {
        private static readonly string[] Vocabulary = ["otter", "tool", "invoice", "weather", "paris"];
        private int _calls;
        private int _texts;
        public int Calls => _calls;
        public int TextsEmbedded => _texts;

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = values.ToList();
            Interlocked.Increment(ref _calls);
            Interlocked.Add(ref _texts, list.Count);
            if (failOn is not null && list.Any(v => v.Contains(failOn, StringComparison.Ordinal)))
                throw new InvalidOperationException("embedder failed");
            var embeddings = list
                .Select(t => new Embedding<float>(
                    Vocabulary.Select(w => t.Contains(w, StringComparison.OrdinalIgnoreCase) ? scale : 0f)
                        .Concat(Enumerable.Repeat(extraDims > 0 ? 0.01f : 0f, extraDims)).ToArray()))
                .ToList();
            if (dropLast) embeddings.RemoveAt(embeddings.Count - 1);
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(embeddings));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
