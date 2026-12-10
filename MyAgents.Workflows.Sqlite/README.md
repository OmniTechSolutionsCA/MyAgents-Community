# MyAgents.Workflows.Sqlite

SQLite workflow checkpointer for **MyAgents Community** (.NET 10 Agent Execution Runtime). `SqliteCheckpointer` stores `WorkflowSnapshot`s in a local SQLite file, using write-ahead logging (WAL).

```csharp
using MyAgents.Core.Workflows;
using MyAgents.Workflows.Sqlite;

using var checkpointer = new SqliteCheckpointer("workflows.db", tableName: "workflow_snapshots");
await checkpointer.SaveAsync(snapshot, cancellationToken);
var restored = await checkpointer.LoadAsync(snapshot.SessionId, cancellationToken);
```

This package exists so that `MyAgents.Core` stays provider-neutral: Core no longer depends on `Microsoft.Data.Sqlite`. If you used `SqliteCheckpointer` from `MyAgents.Core` 1.6.0 or earlier, add this package and `using MyAgents.Workflows.Sqlite;`. The table schema is unchanged, so existing databases keep working.

`FileSystemCheckpointer` and `DistributedCacheCheckpointer` remain in `MyAgents.Core`.
