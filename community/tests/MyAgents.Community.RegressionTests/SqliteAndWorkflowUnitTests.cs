using Microsoft.Extensions.DependencyInjection;
using MyAgents.Core;
using MyAgents.Core.Memory;
using MyAgents.Core.Workflows;
using MyAgents.Memory.Sqlite;
using MyAgents.Workflows.Sqlite;

namespace MyAgents.Tests;

/// <summary>SQLite-backed memory persistence, and workflow checkpoint and resume, using a scripted model.</summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class SqliteAndWorkflowUnitTests
{
    private static string TempPath(string name, string extension) =>
        Path.Combine(Path.GetTempPath(), $"myagents_{name}_{Guid.NewGuid():N}{extension}");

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
                // Best effort: the OS may still hold the file briefly after disposal.
            }
        }
    }

    [Test]
    public async Task SqliteMemory_EntriesPersistAcrossStoreInstances()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("memory", ".db");
        try
        {
            using (var first = new SqliteMemoryStore(path))
            {
                await first.SetAsync(new MemoryEntry("sky", "notes", "The sky is blue.", null, null), ct);
            }

            using var second = new SqliteMemoryStore(path);
            var entry = await second.GetAsync("notes", "sky", ct);
            Assert.That(entry, Is.Not.Null, "The entry was not persisted to the database file.");
            Assert.That(entry!.Content, Is.EqualTo("The sky is blue."));

            var results = await second.SearchAsync("notes", "sky", 5, ct);
            Assert.That(results.Select(r => r.Key), Does.Contain("sky"));
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Test]
    public async Task SqliteMemory_NamespacesAreIsolatedAndDeletesPersist()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("memory-ns", ".db");
        try
        {
            using (var store = new SqliteMemoryStore(path))
            {
                await store.SetAsync(new MemoryEntry("k", "a", "in namespace a", null, null), ct);
                await store.SetAsync(new MemoryEntry("k", "b", "in namespace b", null, null), ct);
                await store.DeleteAsync("a", "k", ct);
            }

            using var reopened = new SqliteMemoryStore(path);
            Assert.That(await reopened.GetAsync("a", "k", ct), Is.Null, "A delete did not persist.");
            var other = await reopened.GetAsync("b", "k", ct);
            Assert.That(other, Is.Not.Null, "Deleting in one namespace removed another namespace's entry.");
            Assert.That(other!.Content, Is.EqualTo("in namespace b"));
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Test]
    public async Task Workflow_ResumesFromCheckpointWithoutRepeatingCompletedAgentCalls()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var path = TempPath("workflow", ".db");
        var chat = new ScriptedChatClient(prompt => prompt.StartsWith("research:", StringComparison.Ordinal)
            ? "Notes: sea otters use tools."
            : "Draft: sea otters use tools.");
        var host = new WorkflowHost(AgentTestKit.CreateSessionFactory(chat, new ServiceCollection().BuildServiceProvider()))
            .RegisterAgent("researcher", new AgentDefinition("researcher", [], "Researches a topic.", []))
            .RegisterAgent("writer", new AgentDefinition("writer", [], "Writes a draft.", []));

        try
        {
            string? sessionId;
            using (var checkpointer = new SqliteCheckpointer(path))
            {
                var crashing = new ReportWorkflow(checkpointer, failAfterResearch: true);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    host.RunAsync(crashing, new ReportState("start", "", ""), ct).AsTask());
                sessionId = crashing.SessionId;
            }

            Assert.That(sessionId, Is.Not.Null, "The workflow session never started.");
            Assert.That(chat.Calls, Is.EqualTo(1), "Only the research step should have run before the crash.");

            // Reopen the database, as a restarted process would, and resume from the saved checkpoint.
            using var reopened = new SqliteCheckpointer(path);
            var snapshot = await reopened.LoadAsync(sessionId!, ct);
            Assert.That(snapshot, Is.Not.Null, "No checkpoint survived the crash.");

            var resumed = await host.ResumeAsync(
                new ReportWorkflow(reopened, failAfterResearch: false),
                snapshot!,
                cancellationToken: ct);

            Assert.That(resumed.Step, Is.EqualTo("done"));
            Assert.That(resumed.Research, Is.EqualTo("Notes: sea otters use tools."));
            Assert.That(resumed.Draft, Is.EqualTo("Draft: sea otters use tools."));
            Assert.That(chat.UserPrompts.Count(p => p.StartsWith("research:", StringComparison.Ordinal)), Is.EqualTo(1),
                "The research step ran again after resuming.");
            Assert.That(chat.UserPrompts.Count(p => p.StartsWith("draft:", StringComparison.Ordinal)), Is.EqualTo(1));
        }
        finally
        {
            TryDelete(path);
        }
    }
}
