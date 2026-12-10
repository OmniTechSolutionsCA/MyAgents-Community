using Microsoft.Data.Sqlite;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers.Sqlite;
using NUnit.Framework;

namespace MyAgents.Community.Tests.Conformance;

/// <summary>Runs the backend conformance suite against <see cref="SqliteAgentRunBackend"/>.</summary>
[TestFixture]
public sealed class SqliteAgentRunBackendConformanceTests : AgentRunBackendConformanceTests
{
    private string _databasePath = null!;

    protected override ValueTask ResetStoreAsync()
    {
        _databasePath = Path.Combine(Path.GetTempPath(), $"myagents-conformance-{Guid.NewGuid():N}.db");
        return ValueTask.CompletedTask;
    }

    protected override ValueTask CleanupStoreAsync()
    {
        // The backend is connection-per-operation and pooled; release the pooled handles before deleting.
        SqliteConnection.ClearAllPools();

        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = _databasePath + suffix;
            if (File.Exists(path))
                File.Delete(path);
        }

        return ValueTask.CompletedTask;
    }

    protected override ValueTask<IAgentRunBackend> CreateBackendAsync(
        AgentRunBackendOptions? options = null,
        TimeProvider? clock = null)
        => ValueTask.FromResult<IAgentRunBackend>(new SqliteAgentRunBackend(_databasePath, clock, options));
}
