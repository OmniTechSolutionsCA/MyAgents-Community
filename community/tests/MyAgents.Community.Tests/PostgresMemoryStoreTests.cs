using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using MyAgents.Core.Memory;
using MyAgents.Memory.Postgres;
using NUnit.Framework;
using Testcontainers.PostgreSql;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class PostgresMemoryStoreTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    [Test]
    public void PostgresVectorMemoryStore_constructor_guards_invalid_arguments()
    {
        var metaInfo = (JsonTypeInfo<Dictionary<string, string>>)JsonOptions.GetTypeInfo(typeof(Dictionary<string, string>));
        var embedder = new StubEmbeddingGenerator();

        Assert.Throws<ArgumentNullException>(() => new PostgresVectorMemoryStore(null!, embedder, 4, metaInfo));
        Assert.Throws<ArgumentException>(() => new PostgresVectorMemoryStore("   ", embedder, 4, metaInfo));
        Assert.Throws<ArgumentNullException>(() => new PostgresVectorMemoryStore("Host=localhost;Database=test", null!, 4, metaInfo));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PostgresVectorMemoryStore("Host=localhost;Database=test", embedder, 0, metaInfo));
    }

    [Test]
    public async Task PostgresVectorMemoryStore_supports_vector_and_lexical_search_with_namespace_isolation()
    {
        PostgreSqlContainer container;
        try
        {
            container = new PostgreSqlBuilder("pgvector/pgvector:pg16").Build();
            await container.StartAsync();
        }
        catch (Exception ex)
        {
            Assert.Ignore($"Docker is not available for Testcontainers: {ex.Message}");
            return;
        }

        await using (container)
        {
            var metaInfo = (JsonTypeInfo<Dictionary<string, string>>)JsonOptions.GetTypeInfo(typeof(Dictionary<string, string>));
            await using var store = new PostgresVectorMemoryStore(
                container.GetConnectionString(),
                new StubEmbeddingGenerator(),
                dimensions: 4,
                metaInfo);

            await store.EnsureSchemaAsync();

            var now = DateTimeOffset.UtcNow;
            await store.SetBatchAsync([
                new MemoryEntry("rx-1", "patient-1", "Amoxicillin 500mg twice daily", new Dictionary<string, string> { ["type"] = "prescription" }, now),
                new MemoryEntry("rx-2", "patient-2", "Amoxicillin 250mg once daily", new Dictionary<string, string> { ["type"] = "prescription" }, now)
            ]);

            var fetched = await store.GetAsync("patient-1", "rx-1");
            Assert.That(fetched, Is.Not.Null);

            var lexicalHits = await store.SearchAsync("patient-1", "Amoxicillin", maxResults: 5);
            Assert.That(lexicalHits, Has.Count.EqualTo(1));

            var vectorHits = await store.VectorSearchAsync("patient-1", "Amoxicillin", maxResults: 5);

            Assert.Multiple(() =>
            {
                Assert.That(vectorHits, Has.Count.EqualTo(1));
                Assert.That(vectorHits[0].Entry.Key, Is.EqualTo("rx-1"));
                Assert.That(lexicalHits[0].Key, Is.EqualTo("rx-1"));
            });
        }
    }

    private sealed class StubEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var list = values.Select(_ => new Embedding<float>(new float[] { 1f, 0f, 0f, 0f })).ToList();
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(list));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
