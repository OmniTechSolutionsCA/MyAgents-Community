using Microsoft.Extensions.AI;
using MyAgents.Core.Memory;
using MyAgents.Core.Workflows;
using MyAgents.Memory.Sqlite;
using MyAgents.Workflows.Sqlite;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0011 §4.5: defects in the moved SQLite stores. They predate the package move, so they are fixed here rather than
/// in the packages' original home.
/// </summary>
[TestFixture]
public sealed class SqliteStoreRemediationTests
{
    /// <summary>S1: <c>Data Source=:memory:</c> must be one shared database, not one per connection.</summary>
    [Test]
    public async Task In_memory_connection_string_keeps_a_single_shared_database()
    {
        using var store = new SqliteMemoryStore("Data Source=:memory:");

        await store.SetAsync(new MemoryEntry("k1", "ns", "hello world"));
        var entry = await store.GetAsync("ns", "k1");
        var matches = await store.SearchAsync("ns", "world");

        Assert.Multiple(() =>
        {
            Assert.That(entry, Is.Not.Null, "A row written on one connection must be visible to every later read.");
            Assert.That(entry!.Content, Is.EqualTo("hello world"));
            Assert.That(matches.Select(match => match.Key), Is.EqualTo(new[] { "k1" }));
        });
    }

    /// <summary>S2: a concurrent set and clear leave the cache and the database in the same state.</summary>
    [Test]
    public async Task Concurrent_set_and_clear_leave_the_cache_and_database_agreeing()
    {
        var databasePath = TemporaryPath("myagents-memory-race");
        try
        {
            using (var store = new SqliteMemoryStore(databasePath))
            {
                for (var i = 0; i < 25; i++)
                {
                    await Task.WhenAll(
                        store.SetAsync(new MemoryEntry($"racy-{i}", "ns", "value")).AsTask(),
                        store.ClearAsync("ns").AsTask());

                    await store.SetAsync(new MemoryEntry($"final-{i}", "ns", "value"));
                }

                using var reopened = new SqliteMemoryStore(databasePath);
                var cachedKeys = (await store.SearchAsync("ns", maxResults: 1000))
                    .Select(entry => entry.Key)
                    .OrderBy(key => key, StringComparer.Ordinal)
                    .ToArray();
                var persistedKeys = (await reopened.SearchAsync("ns", maxResults: 1000))
                    .Select(entry => entry.Key)
                    .OrderBy(key => key, StringComparer.Ordinal)
                    .ToArray();

                Assert.That(cachedKeys, Is.EqualTo(persistedKeys),
                    "The cache must agree with what a fresh store hydrates from the database.");
            }
        }
        finally
        {
            CleanUp(databasePath);
        }
    }

    /// <summary>S3: asking for no results is an empty result, not an exception.</summary>
    [Test]
    public async Task Vector_search_with_a_non_positive_limit_returns_empty()
    {
        var databasePath = TemporaryPath("myagents-memory-vector");
        try
        {
            using var store = new SqliteMemoryStore(databasePath, new StubEmbeddingGenerator());
            await store.SetAsync(new MemoryEntry("k1", "ns", "hello world"));

            Assert.Multiple(async () =>
            {
                Assert.That(await store.VectorSearchAsync("ns", "hello", maxResults: 0), Is.Empty);
                Assert.That(await store.VectorSearchAsync("ns", "hello", maxResults: -3), Is.Empty);
            });
        }
        finally
        {
            CleanUp(databasePath);
        }
    }

    /// <summary>SearchAsync with a non-positive limit returns an empty result.</summary>
    [Test]
    public async Task Search_with_a_non_positive_limit_returns_empty()
    {
        var databasePath = TemporaryPath("myagents-memory-search");
        try
        {
            using var store = new SqliteMemoryStore(databasePath);
            await store.SetAsync(new MemoryEntry("k1", "ns", "hello world"));
            await store.SetAsync(new MemoryEntry("k2", "ns", "other value"));

            var zero = await store.SearchAsync("ns", null, 0);
            var negative = await store.SearchAsync("ns", null, -1);
            var zeroSubstring = await store.SearchAsync("ns", "hello", 0);
            var one = await store.SearchAsync("ns", null, 1);

            Assert.Multiple(() =>
            {
                Assert.That(zero, Is.Empty);
                Assert.That(negative, Is.Empty);
                Assert.That(zeroSubstring, Is.Empty);
                Assert.That(one, Has.Count.EqualTo(1));
            });
        }
        finally
        {
            CleanUp(databasePath);
        }
    }

    /// <summary>S4: the checkpointer validates the table name instead of interpolating it into DDL.</summary>
    [Test]
    public void Checkpointer_rejects_a_table_name_that_is_not_an_identifier()
    {
        var databasePath = TemporaryPath("myagents-checkpointer-validation");
        try
        {
            Assert.Multiple(() =>
            {
                Assert.Throws<ArgumentException>(() =>
                    new SqliteCheckpointer(databasePath, "snapshots; DROP TABLE workflow_snapshots"));
                Assert.Throws<ArgumentException>(() => new SqliteCheckpointer(databasePath, "1invalid"));
                Assert.Throws<ArgumentException>(() => new SqliteCheckpointer(databasePath, "has space"));
            });

            using var checkpointer = new SqliteCheckpointer(databasePath, "custom_snapshots");
            Assert.DoesNotThrowAsync(async () =>
            {
                await checkpointer.SaveAsync(new WorkflowSnapshot("wf-1", 1, "session-1", "{\"step\":1}"));
                Assert.That(await checkpointer.LoadAsync("session-1"), Is.Not.Null);
            });
        }
        finally
        {
            CleanUp(databasePath);
        }
    }

    /// <summary>S4: disposal waits for in-flight work, and repeated disposal is harmless.</summary>
    [Test]
    public void Checkpointer_dispose_is_idempotent_and_rejects_later_use()
    {
        var databasePath = TemporaryPath("myagents-checkpointer-dispose");
        try
        {
            var checkpointer = new SqliteCheckpointer(databasePath);
            checkpointer.Dispose();
            checkpointer.Dispose();

            Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await checkpointer.LoadAsync("session-1"));
        }
        finally
        {
            CleanUp(databasePath);
        }
    }

    private static string TemporaryPath(string prefix) =>
        Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}.db");

    private static void CleanUp(string databasePath)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = databasePath + suffix;
            if (File.Exists(path))
                File.Delete(path);
        }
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
}
