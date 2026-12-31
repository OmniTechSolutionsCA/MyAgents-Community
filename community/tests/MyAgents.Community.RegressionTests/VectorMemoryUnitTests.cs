using Microsoft.Extensions.AI;
using MyAgents.Core.Memory;
using MyAgents.Memory.Sqlite;

namespace MyAgents.Tests;

/// <summary>Vector search over SQLite memory, using a deterministic keyword embedder instead of a model.</summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class VectorMemoryUnitTests
{
    /// <summary>Embeds text as a 0/1 vector over a fixed vocabulary, so similarity is predictable.</summary>
    private sealed class KeywordEmbedder : IEmbeddingGenerator<string, Embedding<float>>
    {
        private static readonly string[] Vocabulary = ["otter", "tool", "invoice", "weather", "paris"];

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var embeddings = values
                .Select(text => new Embedding<float>(
                    Vocabulary.Select(word => text.Contains(word, StringComparison.OrdinalIgnoreCase) ? 1f : 0f).ToArray()))
                .ToList();
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(embeddings));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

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
    public async Task VectorSearch_RanksTheMostRelevantEntryFirst()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("vector-rank");
        try
        {
            using var store = new SqliteMemoryStore(path, new KeywordEmbedder());
            await store.SetAsync(new MemoryEntry("otters", "notes", "Sea otters use a tool to crack shells.", null, null), ct);
            await store.SetAsync(new MemoryEntry("invoice", "notes", "Invoice totals are due monthly.", null, null), ct);

            var results = await store.VectorSearchAsync("notes", "otter tool", maxResults: 2, cancellationToken: ct);

            TestContext.Out.WriteLine($"Ranking: {string.Join(", ", results.Select(r => $"{r.Entry.Key}={r.Score:F3}"))}");
            Assert.That(results, Is.Not.Empty, "Vector search returned nothing.");
            Assert.That(results[0].Entry.Key, Is.EqualTo("otters"), "The most relevant entry did not rank first.");
            Assert.That(results.Count, Is.LessThanOrEqualTo(2));
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Test]
    public async Task VectorSearch_IndexSurvivesReopeningTheDatabase()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("vector-reopen");
        try
        {
            using (var first = new SqliteMemoryStore(path, new KeywordEmbedder()))
            {
                await first.SetAsync(new MemoryEntry("otters", "notes", "Sea otters use a tool to crack shells.", null, null), ct);
                await first.SetAsync(new MemoryEntry("invoice", "notes", "Invoice totals are due monthly.", null, null), ct);
            }

            using var reopened = new SqliteMemoryStore(path, new KeywordEmbedder());
            var results = await reopened.VectorSearchAsync("notes", "invoice", maxResults: 1, cancellationToken: ct);

            Assert.That(results, Is.Not.Empty, "No vectors were found after reopening the database.");
            Assert.That(results[0].Entry.Key, Is.EqualTo("invoice"));
        }
        finally
        {
            TryDelete(path);
        }
    }
}
