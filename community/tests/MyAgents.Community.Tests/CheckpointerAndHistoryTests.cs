using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using MyAgents.Core.Workflows;
using MyAgents.Workflows.Sqlite;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class CheckpointerAndHistoryTests
{
    private sealed class FakeDistributedCache : IDistributedCache
    {
        public Dictionary<string, byte[]> Store { get; } = new(StringComparer.Ordinal);

        public byte[]? Get(string key) => Store.GetValueOrDefault(key);

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) =>
            Task.FromResult(Get(key));

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) =>
            Store[key] = value;

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            Set(key, value, options);
            return Task.CompletedTask;
        }

        public void Refresh(string key) { }

        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

        public void Remove(string key) => Store.Remove(key);

        public Task RemoveAsync(string key, CancellationToken token = default)
        {
            Remove(key);
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task SqliteCheckpointer_RoundTrip_SaveLoadDelete()
    {
        var tempDb = Path.Combine(Path.GetTempPath(), $"myagents_test_{Guid.NewGuid():N}.db");
        try
        {
            using (var checkpointer = new SqliteCheckpointer(tempDb))
            {
                var snapshot = new WorkflowSnapshot(
                    WorkflowId: "test-flow",
                    StateVersion: 1,
                    SessionId: "session-sql-1",
                    StateJson: "{\"step\":\"start\"}");

                await checkpointer.SaveAsync(snapshot);

                var loaded = await checkpointer.LoadAsync("session-sql-1");
                Assert.That(loaded, Is.Not.Null);
                Assert.That(loaded!.WorkflowId, Is.EqualTo("test-flow"));
                Assert.That(loaded.StateVersion, Is.EqualTo(1));
                Assert.That(loaded.SessionId, Is.EqualTo("session-sql-1"));
                Assert.That(loaded.StateJson, Is.EqualTo("{\"step\":\"start\"}"));

                await checkpointer.DeleteAsync("session-sql-1");
                var afterDelete = await checkpointer.LoadAsync("session-sql-1");
                Assert.That(afterDelete, Is.Null);
            }

            var disposedCheckpointer = new SqliteCheckpointer(tempDb);
            disposedCheckpointer.Dispose();

            Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await disposedCheckpointer.LoadAsync("session-sql-1"));
        }
        finally
        {
            if (File.Exists(tempDb))
            {
                try { File.Delete(tempDb); } catch { /* best effort cleanup */ }
            }
        }
    }

    [Test]
    public async Task FileSystemCheckpointer_RoundTrip_SaveLoadDelete()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"myagents_fs_{Guid.NewGuid():N}");
        try
        {
            var checkpointer = new FileSystemCheckpointer(tempDir);
            var snapshot = new WorkflowSnapshot(
                WorkflowId: "wf-fs",
                StateVersion: 2,
                SessionId: "session-fs-99",
                StateJson: "{\"counter\":42}");

            await checkpointer.SaveAsync(snapshot);

            var loaded = await checkpointer.LoadAsync("session-fs-99");
            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded!.WorkflowId, Is.EqualTo("wf-fs"));
            Assert.That(loaded.StateVersion, Is.EqualTo(2));
            Assert.That(loaded.SessionId, Is.EqualTo("session-fs-99"));
            Assert.That(loaded.StateJson, Is.EqualTo("{\"counter\":42}"));

            await checkpointer.DeleteAsync("session-fs-99");
            var afterDelete = await checkpointer.LoadAsync("session-fs-99");
            Assert.That(afterDelete, Is.Null);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    [Test]
    public async Task FileSystemCheckpointer_ConcurrentSaveAndLoad_DoesNotThrowOrReadPartialFiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"myagents_fs_rw_{Guid.NewGuid():N}");
        try
        {
            var checkpointer = new FileSystemCheckpointer(tempDir);
            var payload = new string('x', 200_000);
            var snapshot = new WorkflowSnapshot(
                WorkflowId: "wf-rw",
                StateVersion: 1,
                SessionId: "rw-session",
                StateJson: $"\"{payload}\"");

            var errors = new ConcurrentQueue<Exception>();

            var saveTask = Task.Run(async () =>
            {
                for (var i = 0; i < 60; i++)
                {
                    try
                    {
                        await checkpointer.SaveAsync(snapshot with { StateVersion = i + 1 });
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                    }
                }
            });

            var loadTask = Task.Run(async () =>
            {
                for (var i = 0; i < 60; i++)
                {
                    try
                    {
                        // A partial read would surface here as a JsonException.
                        var loaded = await checkpointer.LoadAsync("rw-session");
                        if (loaded is not null)
                            Assert.That(loaded.StateVersion, Is.InRange(1, 60));
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                    }
                }
            });

            await Task.WhenAll(saveTask, loadTask);

            Assert.That(errors, Is.Empty);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    [Test]
    public async Task FileSystemCheckpointer_FailedSave_LeavesPreviousCheckpointIntactWithoutTempLitter()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"myagents_fs_fail_{Guid.NewGuid():N}");
        try
        {
            var checkpointer = new FileSystemCheckpointer(tempDir);
            var snapshot = new WorkflowSnapshot(
                WorkflowId: "wf-fail",
                StateVersion: 1,
                SessionId: "fail-session",
                StateJson: "{\"v\":1}");

            await checkpointer.SaveAsync(snapshot);

            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();
            Assert.CatchAsync<OperationCanceledException>(async () =>
                await checkpointer.SaveAsync(snapshot with { StateVersion = 2 }, cts.Token));

            var loaded = await checkpointer.LoadAsync("fail-session");
            Assert.Multiple(() =>
            {
                Assert.That(loaded, Is.Not.Null);
                Assert.That(loaded!.StateVersion, Is.EqualTo(1));
                Assert.That(Directory.EnumerateFiles(tempDir, "*.tmp.*"), Is.Empty);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    [Test]
    public async Task FileSystemCheckpointer_FailedMove_CleansUpTempFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"myagents_fs_move_{Guid.NewGuid():N}");
        try
        {
            var checkpointer = new FileSystemCheckpointer(tempDir);

            // A directory at the canonical checkpoint path makes the atomic replace fail
            // after the temp file was written, exercising the failure cleanup path.
            var fingerprint = Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("blocked-session")));
            Directory.CreateDirectory(Path.Combine(tempDir, $"blocked-session-{fingerprint}.checkpoint.json"));

            var snapshot = new WorkflowSnapshot(
                WorkflowId: "wf-blocked",
                StateVersion: 1,
                SessionId: "blocked-session",
                StateJson: "{}");

            Assert.CatchAsync<Exception>(async () => await checkpointer.SaveAsync(snapshot));

            Assert.That(Directory.EnumerateFiles(tempDir, "*.tmp.*"), Is.Empty);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    [Test]
    public async Task FileSystemCheckpointer_LongSessionId_RoundTripsAndDeletes()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"myagents_fs_long_{Guid.NewGuid():N}");
        try
        {
            var checkpointer = new FileSystemCheckpointer(tempDir);
            var longSessionId = new string('a', 307);
            var snapshot = new WorkflowSnapshot(
                WorkflowId: "wf-long",
                StateVersion: 1,
                SessionId: longSessionId,
                StateJson: "{\"v\":1}");

            await checkpointer.SaveAsync(snapshot);

            var loaded = await checkpointer.LoadAsync(longSessionId);
            Assert.Multiple(() =>
            {
                Assert.That(loaded, Is.Not.Null);
                Assert.That(loaded!.SessionId, Is.EqualTo(longSessionId));
                Assert.That(loaded.StateJson, Is.EqualTo("{\"v\":1}"));
            });

            await checkpointer.DeleteAsync(longSessionId);
            Assert.That(await checkpointer.LoadAsync(longSessionId), Is.Null);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    [Test]
    public async Task FileSystemCheckpointer_LongSessionIdsWithSharedPrefix_GetDistinctFiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"myagents_fs_prefix_{Guid.NewGuid():N}");
        try
        {
            var checkpointer = new FileSystemCheckpointer(tempDir);
            var sharedPrefix = new string('p', 200);
            var id1 = sharedPrefix + "tail-1";
            var id2 = sharedPrefix + "tail-2";

            await checkpointer.SaveAsync(new WorkflowSnapshot("wf", 1, id1, "{\"id\":1}"));
            await checkpointer.SaveAsync(new WorkflowSnapshot("wf", 2, id2, "{\"id\":2}"));

            var loaded1 = await checkpointer.LoadAsync(id1);
            var loaded2 = await checkpointer.LoadAsync(id2);
            Assert.Multiple(() =>
            {
                Assert.That(loaded1, Is.Not.Null);
                Assert.That(loaded1!.StateJson, Is.EqualTo("{\"id\":1}"));
                Assert.That(loaded2, Is.Not.Null);
                Assert.That(loaded2!.StateJson, Is.EqualTo("{\"id\":2}"));
                Assert.That(Directory.GetFiles(tempDir, "*.checkpoint.json"), Has.Length.EqualTo(2));
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    [Test]
    public void FileSystemCheckpointer_ShortSessionId_UsesCanonicalFingerprintedFileName()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"myagents_fs_short_{Guid.NewGuid():N}");
        try
        {
            var checkpointer = new FileSystemCheckpointer(tempDir);

            checkpointer.SaveAsync(new WorkflowSnapshot("wf", 1, "short/id:1", "{}")).AsTask()
                .GetAwaiter().GetResult();

            var files = Directory.GetFiles(tempDir, "*.checkpoint.json");
            Assert.That(files, Has.Length.EqualTo(1));
            Assert.That(Path.GetFileName(files[0]), Does.StartWith("short_id_1-"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    [Test]
    public async Task FileSystemCheckpointer_SessionIdsDifferingOnlyByCase_KeepSeparateCheckpoints()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"myagents_fs_case_{Guid.NewGuid():N}");
        try
        {
            var checkpointer = new FileSystemCheckpointer(tempDir);

            await checkpointer.SaveAsync(new WorkflowSnapshot("wf", 1, "Alpha", "{\"owner\":\"upper\"}"));
            await checkpointer.SaveAsync(new WorkflowSnapshot("wf", 1, "alpha", "{\"owner\":\"lower\"}"));

            var upper = await checkpointer.LoadAsync("Alpha");
            var lower = await checkpointer.LoadAsync("alpha");
            Assert.Multiple(() =>
            {
                Assert.That(upper!.StateJson, Is.EqualTo("{\"owner\":\"upper\"}"));
                Assert.That(upper.SessionId, Is.EqualTo("Alpha"));
                Assert.That(lower!.StateJson, Is.EqualTo("{\"owner\":\"lower\"}"));
                Assert.That(lower.SessionId, Is.EqualTo("alpha"));
                Assert.That(Directory.GetFiles(tempDir, "*.checkpoint.json"), Has.Length.EqualTo(2));
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    [Test]
    public async Task FileSystemCheckpointer_Load_ReturnsNullWhenOnlyADifferentlyCasedIdWasSaved()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"myagents_fs_case2_{Guid.NewGuid():N}");
        try
        {
            var checkpointer = new FileSystemCheckpointer(tempDir);
            await checkpointer.SaveAsync(new WorkflowSnapshot("wf", 1, "Alpha", "{\"owner\":\"upper\"}"));

            Assert.That(await checkpointer.LoadAsync("alpha"), Is.Null);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    [Test]
    public async Task FileSystemCheckpointer_LegacyPlainNamedFile_IsReadableWhenSessionIdMatches()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"myagents_fs_legacy_{Guid.NewGuid():N}");
        try
        {
            var checkpointer = new FileSystemCheckpointer(tempDir);

            // A checkpoint written by a pre-fingerprinting version of this class.
            var legacyJson = "{\"workflowId\":\"wf\",\"stateVersion\":1,\"sessionId\":\"Alpha\",\"stateJson\":\"{\\\"v\\\":1}\"}";
            await File.WriteAllTextAsync(Path.Combine(tempDir, "Alpha.checkpoint.json"), legacyJson);

            var loaded = await checkpointer.LoadAsync("Alpha");
            Assert.Multiple(() =>
            {
                Assert.That(loaded, Is.Not.Null);
                Assert.That(loaded!.SessionId, Is.EqualTo("Alpha"));
                Assert.That(loaded.StateJson, Is.EqualTo("{\"v\":1}"));
            });

            // A legacy file whose embedded session id does not match must never be returned.
            var foreignJson = "{\"workflowId\":\"wf\",\"stateVersion\":1,\"sessionId\":\"Beta\",\"stateJson\":\"{}\"}";
            await File.WriteAllTextAsync(Path.Combine(tempDir, "Gamma.checkpoint.json"), foreignJson);
            Assert.That(await checkpointer.LoadAsync("Gamma"), Is.Null);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    [Test]
    public async Task FileSystemCheckpointer_SanitizationCollision_KeepsSeparateCheckpoints()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"myagents_fs_san_{Guid.NewGuid():N}");
        try
        {
            var checkpointer = new FileSystemCheckpointer(tempDir);

            await checkpointer.SaveAsync(new WorkflowSnapshot("wf", 1, "team/alpha", "{\"owner\":\"slash\"}"));
            await checkpointer.SaveAsync(new WorkflowSnapshot("wf", 2, "team_alpha", "{\"owner\":\"underscore\"}"));

            var slash = await checkpointer.LoadAsync("team/alpha");
            var underscore = await checkpointer.LoadAsync("team_alpha");
            Assert.Multiple(() =>
            {
                Assert.That(slash!.StateJson, Is.EqualTo("{\"owner\":\"slash\"}"));
                Assert.That(underscore!.StateJson, Is.EqualTo("{\"owner\":\"underscore\"}"));
                Assert.That(Directory.GetFiles(tempDir, "*.checkpoint.json"), Has.Length.EqualTo(2));
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    [Test]
    public async Task FileSystemGraphHistoryStore_SavesSnapshots_ListsAndRetrievesById()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"myagents_graph_fs_{Guid.NewGuid():N}");
        try
        {
            var store = new FileSystemGraphHistoryStore(tempDir);

            var snap1 = new GraphSnapshot(
                SnapshotId: "snap-1",
                SessionId: "session-graph-1",
                WorkflowId: "graph-flow",
                NodeName: "node-a",
                StateVersion: 1,
                StateJson: "{\"stage\":1}",
                CreatedAt: DateTimeOffset.UtcNow);

            var snap2 = new GraphSnapshot(
                SnapshotId: "snap-2",
                SessionId: "session-graph-1",
                WorkflowId: "graph-flow",
                NodeName: "node-b",
                StateVersion: 2,
                StateJson: "{\"stage\":2}",
                CreatedAt: DateTimeOffset.UtcNow);

            await store.SaveSnapshotAsync(snap1);
            await store.SaveSnapshotAsync(snap2);

            var list = await store.ListSnapshotsAsync("session-graph-1");
            Assert.That(list.Count, Is.EqualTo(2));
            Assert.That(list[0].SnapshotId, Is.EqualTo("snap-1"));
            Assert.That(list[0].StateVersion, Is.EqualTo(1));
            Assert.That(list[1].SnapshotId, Is.EqualTo("snap-2"));
            Assert.That(list[1].StateVersion, Is.EqualTo(2));

            var fetched = await store.GetSnapshotAsync("snap-1");
            Assert.That(fetched, Is.Not.Null);
            Assert.That(fetched!.NodeName, Is.EqualTo("node-a"));
            Assert.That(fetched.StateJson, Is.EqualTo("{\"stage\":1}"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    [Test]
    public async Task DistributedCacheCheckpointer_SavesAndLoadsWithPrefix()
    {
        var fakeCache = new FakeDistributedCache();
        var checkpointer = new DistributedCacheCheckpointer(fakeCache, keyPrefix: "custom:prefix:");

        var snapshot = new WorkflowSnapshot(
            WorkflowId: "cache-flow",
            StateVersion: 3,
            SessionId: "sess-cache-1",
            StateJson: "{\"status\":\"cached\"}");

        await checkpointer.SaveAsync(snapshot);

        Assert.That(fakeCache.Store.ContainsKey("custom:prefix:sess-cache-1"), Is.True);

        var loaded = await checkpointer.LoadAsync("sess-cache-1");
        Assert.That(loaded, Is.Not.Null);
        Assert.That(loaded!.WorkflowId, Is.EqualTo("cache-flow"));
        Assert.That(loaded.StateVersion, Is.EqualTo(3));
        Assert.That(loaded.SessionId, Is.EqualTo("sess-cache-1"));

        await checkpointer.DeleteAsync("sess-cache-1");
        Assert.That(fakeCache.Store.ContainsKey("custom:prefix:sess-cache-1"), Is.False);

        var afterDelete = await checkpointer.LoadAsync("sess-cache-1");
        Assert.That(afterDelete, Is.Null);
    }

    [Test]
    public async Task FileSystemCheckpointer_cancelled_queued_save_releases_lock_entry()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"myagents_fs_cancel_{Guid.NewGuid():N}");
        try
        {
            var checkpointer = new FileSystemCheckpointer(tempDir);
            var sessionId = "cancel-session";

            // Hold the private per-session lock entry to simulate an in-progress save.
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var acquire = typeof(FileSystemCheckpointer).GetMethod("AcquireLockEntry", flags)!;
            var release = typeof(FileSystemCheckpointer).GetMethod("ReleaseLockEntry", flags)!;
            var locks = typeof(FileSystemCheckpointer).GetField("_locks", flags)!.GetValue(checkpointer)!;

            var lockEntry = acquire.Invoke(checkpointer, [sessionId])!;
            var semaphore = (SemaphoreSlim)lockEntry.GetType().GetProperty("Semaphore")!.GetValue(lockEntry)!;
            var activeUsers = lockEntry.GetType().GetProperty("ActiveUsers")!;
            var containsKey = locks.GetType().GetMethod("ContainsKey")!;

            semaphore.Wait();

            using var cts = new CancellationTokenSource();
            var snapshot = new WorkflowSnapshot("wf", 1, sessionId, "{}");
            var saveTask = checkpointer.SaveAsync(snapshot, cts.Token).AsTask();

            for (var i = 0; i < 100 && (int)activeUsers.GetValue(lockEntry)! < 2; i++)
                await Task.Delay(10);

            Assert.Multiple(() =>
            {
                Assert.That(activeUsers.GetValue(lockEntry), Is.EqualTo(2), "The queued save must have acquired a user reference.");
                Assert.That(saveTask.IsCompleted, Is.False, "The queued save must be waiting for the lock.");
            });

            await cts.CancelAsync();
            Assert.CatchAsync<OperationCanceledException>(async () => await saveTask);

            Assert.That(activeUsers.GetValue(lockEntry), Is.EqualTo(1),
                "The cancelled waiter must release its reference while the other save still holds the lock.");

            semaphore.Release();
            release.Invoke(checkpointer, [sessionId, lockEntry]);

            Assert.That(containsKey.Invoke(locks, [sessionId]), Is.False,
                "The lock entry must be removed once the last user releases it.");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }
}
