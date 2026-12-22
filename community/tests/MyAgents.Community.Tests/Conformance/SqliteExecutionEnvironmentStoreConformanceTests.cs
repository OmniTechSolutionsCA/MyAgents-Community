using Microsoft.Data.Sqlite;
using MyAgents.Core.Environments;
using MyAgents.Runtime.Workers.Sqlite;
using NUnit.Framework;

namespace MyAgents.Community.Tests.Conformance;

/// <summary>Runs the execution environment store conformance suite against <see cref="SqliteExecutionEnvironmentStore"/>.</summary>
[TestFixture]
public sealed class SqliteExecutionEnvironmentStoreConformanceTests : ExecutionEnvironmentStoreConformanceTests
{
    private string _databasePath = null!;

    protected override ValueTask ResetStoreAsync()
    {
        _databasePath = Path.Combine(Path.GetTempPath(), $"myagents-env-conformance-{Guid.NewGuid():N}.db");
        return ValueTask.CompletedTask;
    }

    protected override ValueTask CleanupStoreAsync()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = _databasePath + suffix;
            if (File.Exists(path))
                File.Delete(path);
        }
        return ValueTask.CompletedTask;
    }

    protected override ValueTask<IExecutionEnvironmentStore> CreateStoreAsync()
        => ValueTask.FromResult<IExecutionEnvironmentStore>(new SqliteExecutionEnvironmentStore(_databasePath));
}
