using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Workflows;

namespace MyAgents.Tests;

/// <summary>
/// <see cref="FileSystemCheckpointer"/> on its own, and a crash-and-resume workflow that checkpoints to disk.
/// Each test uses its own temporary directory, which is removed afterwards.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class FileSystemCheckpointerUnitTests
{
    private string _directory = string.Empty;

    [SetUp]
    public void SetUp() =>
        _directory = Path.Combine(Path.GetTempPath(), $"myagents_fs_{Guid.NewGuid():N}");

    [TearDown]
    public void TearDown()
    {
        try
        {
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a file may still be held briefly on Windows.
        }
    }

    private static WorkflowSnapshot Snapshot(string sessionId, string state) =>
        new("report-workflow", 1, sessionId, state);

    [Test]
    public async Task SaveThenLoad_ReturnsTheSameSnapshot()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var checkpointer = new FileSystemCheckpointer(_directory);
        var saved = Snapshot("session-1", """{"Step":"researched"}""");

        await checkpointer.SaveAsync(saved, ct);
        var loaded = await checkpointer.LoadAsync("session-1", ct);

        Assert.That(loaded, Is.EqualTo(saved));
    }

    [Test]
    public async Task LoadUnknownSession_ReturnsNull()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var checkpointer = new FileSystemCheckpointer(_directory);

        Assert.That(await checkpointer.LoadAsync("never-saved", ct), Is.Null);
    }

    [Test]
    public async Task Save_ReplacesTheEarlierCheckpointForTheSameSession()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var checkpointer = new FileSystemCheckpointer(_directory);

        await checkpointer.SaveAsync(Snapshot("session-2", """{"Step":"start"}"""), ct);
        await checkpointer.SaveAsync(Snapshot("session-2", """{"Step":"done"}"""), ct);

        var loaded = await checkpointer.LoadAsync("session-2", ct);
        Assert.That(loaded!.StateJson, Is.EqualTo("""{"Step":"done"}"""));
        Assert.That(Directory.GetFiles(_directory).Length, Is.EqualTo(1), "A second checkpoint should overwrite, not add a file.");
    }

    [Test]
    public async Task Delete_RemovesTheCheckpointAndItsFile()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var checkpointer = new FileSystemCheckpointer(_directory);
        await checkpointer.SaveAsync(Snapshot("session-3", "{}"), ct);
        Assert.That(Directory.GetFiles(_directory).Length, Is.EqualTo(1), "Precondition failed: nothing was written.");

        await checkpointer.DeleteAsync("session-3", ct);

        Assert.That(await checkpointer.LoadAsync("session-3", ct), Is.Null);
        Assert.That(Directory.GetFiles(_directory), Is.Empty);
    }

    [Test]
    public async Task Checkpoints_SurviveAFreshInstanceOnTheSameDirectory()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await new FileSystemCheckpointer(_directory).SaveAsync(Snapshot("session-4", """{"Step":"kept"}"""), ct);

        var reopened = new FileSystemCheckpointer(_directory);

        Assert.That((await reopened.LoadAsync("session-4", ct))!.StateJson, Is.EqualTo("""{"Step":"kept"}"""));
    }

    [Test]
    public async Task SessionIdsWithPathCharacters_AreStoredSafelyAndLoadBackUnderTheirOwnId()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var checkpointer = new FileSystemCheckpointer(_directory);

        await checkpointer.SaveAsync(Snapshot("team/alpha", "{}"), ct);

        var loaded = await checkpointer.LoadAsync("team/alpha", ct);
        Assert.That(loaded, Is.Not.Null, "A session id containing '/' could not be loaded back.");
        Assert.That(loaded!.SessionId, Is.EqualTo("team/alpha"));
        var fileName = Path.GetFileName(Directory.GetFiles(_directory).Single());
        Assert.That(fileName, Does.Not.Contain("/").And.Not.Contain("\\"));
    }

    /// <summary>
    /// Defect, not yet reported: the file name is the session id with invalid characters replaced by '_',
    /// so "team/alpha" and "team_alpha" map to the same file. Saving one silently overwrites the other.
    /// Observed on the published 2.2.0 package: only team_alpha.checkpoint.json is written.
    /// </summary>
    [Test]
    public async Task SessionIdsThatSanitiseToTheSameName_DoNotOverwriteEachOther()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var checkpointer = new FileSystemCheckpointer(_directory);

        await checkpointer.SaveAsync(Snapshot("team/alpha", """{"Owner":"slash"}"""), ct);
        await checkpointer.SaveAsync(Snapshot("team_alpha", """{"Owner":"underscore"}"""), ct);

        var slash = await checkpointer.LoadAsync("team/alpha", ct);
        var underscore = await checkpointer.LoadAsync("team_alpha", ct);
        TestContext.Out.WriteLine($"Files: {string.Join(", ", Directory.GetFiles(_directory).Select(Path.GetFileName))}");
        Assert.That(slash!.StateJson, Is.EqualTo("""{"Owner":"slash"}"""), "The 'team/alpha' checkpoint was overwritten by another session.");
        Assert.That(underscore!.StateJson, Is.EqualTo("""{"Owner":"underscore"}"""));
    }

    [Test]
    public async Task Workflow_ResumesAfterACrash_FromAFileCheckpoint_WithoutRepeatingCompletedAgentCalls()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(prompt => prompt.StartsWith("research:", StringComparison.Ordinal)
            ? "Notes: sea otters use tools."
            : "Draft: sea otters use tools.");
        var host = new WorkflowHost(AgentTestKit.CreateSessionFactory(chat, new ServiceCollection().BuildServiceProvider()))
            .RegisterAgent("researcher", new AgentDefinition("researcher", [], "Researches a topic.", []))
            .RegisterAgent("writer", new AgentDefinition("writer", [], "Writes a draft.", []));

        var crashing = new ReportWorkflow(new FileSystemCheckpointer(_directory), failAfterResearch: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.RunAsync(crashing, new ReportState("start", "", ""), ct).AsTask());
        var sessionId = crashing.SessionId;

        Assert.That(sessionId, Is.Not.Null, "The workflow session never started.");
        Assert.That(chat.Calls, Is.EqualTo(1), "Only the research step should have run before the crash.");

        // A fresh checkpointer on the same directory, as a restarted process would have.
        var reopened = new FileSystemCheckpointer(_directory);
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
    }
}
