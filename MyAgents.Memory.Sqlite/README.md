# MyAgents.Memory.Sqlite

SQLite memory store for **MyAgents Community** (.NET 10 Agent Execution Runtime). `SqliteMemoryStore` persists memory entries, JSON metadata and normalized float embeddings in a WAL-mode SQLite file, and keeps an in-memory copy for SIMD (`TensorPrimitives.Dot`) vector search. It implements `IVectorMemoryStore` and `IMemoryStoreChangeNotifier`, so the `BM25Index` used by hybrid retrieval stays in sync.

```csharp
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Memory.Sqlite;

var services = new ServiceCollection();
services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddingGenerator);

// Registers SqliteMemoryStore as IMemoryStore + IVectorMemoryStore and adds HybridMemoryRetriever.
services.AddSqliteMemoryStore("knowledge.db");
```

This package exists so that `MyAgents.Memory` stays provider-neutral: it no longer depends on `Microsoft.Data.Sqlite`. If you used `SqliteMemoryStore` or `AddSqliteMemoryStore` from `MyAgents.Memory` 1.6.0 or earlier, add this package and `using MyAgents.Memory.Sqlite;`. The database schema is unchanged, so existing files keep working.
