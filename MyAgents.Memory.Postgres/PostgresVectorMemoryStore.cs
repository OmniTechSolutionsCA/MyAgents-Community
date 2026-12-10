using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using System.Text.Json;
using System.Text;
using Microsoft.Extensions.AI;
using MyAgents.Core.Memory;
using MyAgents.Postgres.Internal;
using Npgsql;

namespace MyAgents.Memory.Postgres;

/// <summary>
/// PostgreSQL (<c>pgvector</c> + <c>tsvector</c>) backed <see cref="IVectorMemoryStore"/>
/// for shared multi-node semantic and lexical RAG memory.
/// </summary>
public sealed class PostgresVectorMemoryStore : IVectorMemoryStore, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embeddingGenerator;
    private readonly int _dimensions;
    private readonly JsonTypeInfo<Dictionary<string, string>> _metadataTypeInfo;

    /// <summary>Creates a PostgreSQL vector memory store from a connection string.</summary>
    public PostgresVectorMemoryStore(
        string connectionString,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int dimensions,
        JsonTypeInfo<Dictionary<string, string>> metadataTypeInfo)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dimensions);
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _ownsDataSource = true;
        _embeddingGenerator = embeddingGenerator ?? throw new ArgumentNullException(nameof(embeddingGenerator));
        _dimensions = dimensions;
        _metadataTypeInfo = metadataTypeInfo ?? throw new ArgumentNullException(nameof(metadataTypeInfo));
    }

    /// <summary>Ensures the <c>vector</c> extension, <c>memory_entries</c> table, and HNSW/GIN indexes exist.</summary>
    internal const string SchemaComponent = "memory";

    /// <summary>The schema version this build writes.</summary>
    internal const int CurrentSchemaVersion = 1;

    /// <summary>The oldest database version this build can read.</summary>
    internal const int MinimumCompatibleSchemaVersion = 1;

    /// <inheritdoc />
    public async ValueTask EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        await PostgresSchemaLock.ExecuteAsync(
            _dataSource,
            async (connection, transaction, token) =>
            {
                await PostgresSchemaVersion.EnsureAsync(
                    connection,
                    transaction,
                    SchemaComponent,
                    CurrentSchemaVersion,
                    MinimumCompatibleSchemaVersion,
                    "memory_entries",
                    version => version == 1
                        ? $"""
            CREATE EXTENSION IF NOT EXISTS vector;
            CREATE TABLE IF NOT EXISTS memory_entries (
                ns TEXT NOT NULL,
                key TEXT NOT NULL,
                content TEXT NOT NULL,
                metadata_json JSONB NULL,
                updated_at TIMESTAMPTZ NOT NULL,
                embedding vector({_dimensions}) NOT NULL,
                search_vector tsvector GENERATED ALWAYS AS (to_tsvector('english', content)) STORED,
                PRIMARY KEY (ns, key)
            );
            CREATE INDEX IF NOT EXISTS ix_memory_entries_embedding
                ON memory_entries USING hnsw (embedding vector_cosine_ops);
            CREATE INDEX IF NOT EXISTS ix_memory_entries_search_vector
                ON memory_entries USING gin (search_vector);
            """
                        : throw new ArgumentOutOfRangeException(nameof(version), version, "Unknown memory schema version."),
                    token).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<MemoryEntry?> GetAsync(string ns, string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ns);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await using var cmd = _dataSource.CreateCommand("""
            SELECT ns, key, content, metadata_json::text, updated_at
            FROM memory_entries
            WHERE ns = $1 AND key = $2;
            """);
        cmd.Parameters.AddWithValue(ns);
        cmd.Parameters.AddWithValue(key);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadEntry(reader) : null;
    }

    /// <inheritdoc />
    public async ValueTask SetAsync(MemoryEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await SetBatchAsync([entry], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask SetBatchAsync(IReadOnlyList<MemoryEntry> entries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
            return;

        var embeddings = await _embeddingGenerator
            .GenerateAsync(entries.Select(e => e.Content), cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var vectorLiteral = FormatVector(embeddings[i].Vector.Span);
            var metadataJson = entry.Metadata is null
                ? null
                : JsonSerializer.Serialize(new Dictionary<string, string>(entry.Metadata), _metadataTypeInfo);

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO memory_entries (ns, key, content, metadata_json, updated_at, embedding)
                VALUES ($1, $2, $3, $4::jsonb, $5, $6::vector)
                ON CONFLICT (ns, key) DO UPDATE SET
                    content = EXCLUDED.content,
                    metadata_json = EXCLUDED.metadata_json,
                    updated_at = EXCLUDED.updated_at,
                    embedding = EXCLUDED.embedding;
                """;
            cmd.Parameters.AddWithValue(entry.Namespace);
            cmd.Parameters.AddWithValue(entry.Key);
            cmd.Parameters.AddWithValue(entry.Content);
            cmd.Parameters.AddWithValue((object?)metadataJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue(DateTimeOffset.UtcNow);
            cmd.Parameters.AddWithValue(vectorLiteral);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DeleteAsync(string ns, string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ns);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await using var cmd = _dataSource.CreateCommand("DELETE FROM memory_entries WHERE ns = $1 AND key = $2;");
        cmd.Parameters.AddWithValue(ns);
        cmd.Parameters.AddWithValue(key);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<MemoryEntry>> SearchAsync(
        string ns,
        string? query = null,
        int maxResults = 10,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ns);
        if (string.IsNullOrWhiteSpace(query))
            return await ListAsync(ns, maxResults, cancellationToken).ConfigureAwait(false);

        await using var cmd = _dataSource.CreateCommand("""
            SELECT ns, key, content, metadata_json::text, updated_at
            FROM memory_entries
            WHERE ns = $1
              AND search_vector @@ plainto_tsquery('english', $2)
            ORDER BY ts_rank_cd(search_vector, plainto_tsquery('english', $2)) DESC
            LIMIT $3;
            """);
        cmd.Parameters.AddWithValue(ns);
        cmd.Parameters.AddWithValue(query);
        cmd.Parameters.AddWithValue(maxResults);

        var results = new List<MemoryEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            results.Add(ReadEntry(reader));
        return results;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<MemoryEntry>> ListAsync(
        string ns,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ns);

        await using var cmd = _dataSource.CreateCommand("""
            SELECT ns, key, content, metadata_json::text, updated_at
            FROM memory_entries
            WHERE ns = $1
            ORDER BY updated_at DESC
            LIMIT $2;
            """);
        cmd.Parameters.AddWithValue(ns);
        cmd.Parameters.AddWithValue(limit);

        var results = new List<MemoryEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            results.Add(ReadEntry(reader));
        return results;
    }

    /// <inheritdoc />
    public async ValueTask ClearAsync(string ns, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ns);

        await using var cmd = _dataSource.CreateCommand("DELETE FROM memory_entries WHERE ns = $1;");
        cmd.Parameters.AddWithValue(ns);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<VectorSearchResult>> VectorSearchAsync(
        string ns,
        string query,
        int maxResults = 5,
        float minScore = 0.0f,
        IReadOnlyDictionary<string, string>? metadataFilters = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ns);
        ArgumentException.ThrowIfNullOrWhiteSpace(query);

        var embeddings = await _embeddingGenerator
            .GenerateAsync([query], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var vectorLiteral = FormatVector(embeddings[0].Vector.Span);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var setCmd = conn.CreateCommand())
        {
            setCmd.Transaction = tx;
            setCmd.CommandText = "SET LOCAL hnsw.iterative_scan = relaxed_order;";
            await setCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT ns, key, content, metadata_json::text, updated_at,
                   (1.0 - (embedding <=> $2::vector))::real AS score
            FROM memory_entries
            WHERE ns = $1
            ORDER BY embedding <=> $2::vector ASC
            LIMIT $3;
            """;
        cmd.Parameters.AddWithValue(ns);
        cmd.Parameters.AddWithValue(vectorLiteral);
        cmd.Parameters.AddWithValue(maxResults);

        var results = new List<VectorSearchResult>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var score = reader.GetFloat(5);
            if (score < minScore)
                continue;

            var entry = ReadEntry(reader);
            if (metadataFilters is not null && !MatchesMetadata(entry.Metadata, metadataFilters))
                continue;

            results.Add(new VectorSearchResult(entry, score));
        }
        return results;
    }

    private MemoryEntry ReadEntry(NpgsqlDataReader reader)
    {
        var ns = reader.GetString(0);
        var key = reader.GetString(1);
        var content = reader.GetString(2);
        var metadataJson = reader.IsDBNull(3) ? null : reader.GetString(3);
        var updatedAt = reader.GetFieldValue<DateTimeOffset>(4);

        IReadOnlyDictionary<string, string>? metadata = metadataJson is null
            ? null
            : JsonSerializer.Deserialize(metadataJson, _metadataTypeInfo);

        return new MemoryEntry(key, ns, content, metadata, updatedAt);
    }

    private static bool MatchesMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        IReadOnlyDictionary<string, string> filters)
    {
        if (metadata is null)
            return false;

        foreach (var (k, v) in filters)
        {
            if (!metadata.TryGetValue(k, out var actual) || !string.Equals(actual, v, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static string FormatVector(ReadOnlySpan<float> values)
    {
        var sb = new StringBuilder("[");
        for (var i = 0; i < values.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(values[i].ToString("G9", CultureInfo.InvariantCulture));
        }
        sb.Append(']');
        return sb.ToString();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
        => _ownsDataSource ? _dataSource.DisposeAsync() : ValueTask.CompletedTask;
}
