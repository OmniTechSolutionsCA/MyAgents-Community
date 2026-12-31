using Microsoft.Data.Sqlite;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Runtime.Chat;
using MyAgents.Runtime.Workers.Sqlite;

namespace MyAgents.Tests;

/// <summary>
/// Persistent session approvals (<see cref="SqliteSessionApprovalMemory"/>): which decisions become standing grants, how
/// the three session scopes match later calls, isolation between sessions, persistence across instances, and the grant
/// short-circuiting the approval policy on a later turn of the real runtime.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class SessionApprovalMemoryUnitTests
{
    private string _path = null!;

    [SetUp]
    public void SetUp() => _path = Path.Combine(Path.GetTempPath(), $"myagents_approvals_{Guid.NewGuid():N}.db");

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            try
            {
                if (File.Exists(file))
                    File.Delete(file);
            }
            catch (IOException)
            {
                // SQLite may still hold the file; the OS temp folder is cleaned eventually.
            }
        }
    }

    private SqliteSessionApprovalMemory NewMemory() => new($"Data Source={_path}");

    private static ToolApprovalRequest Call(string session, string tool, string args = """{"name":"a"}""") =>
        new($"id-{Guid.NewGuid():N}", session, tool, args, DateTimeOffset.UtcNow);

    // ---------------------------------------------------------------- What is remembered

    [Test]
    public async Task AOnceApproval_IsNotRemembered()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = NewMemory();
        var call = Call("s1", "delete_file");

        await memory.RecordDecisionAsync(call, ToolApprovalDecision.Approve(scope: ApprovalScope.Once), ct);

        Assert.That(await memory.TryGetGrantedDecisionAsync(call, ct), Is.Null);
    }

    [Test]
    public async Task ARejection_IsNeverRemembered_EvenWithASessionScope()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = NewMemory();
        var call = Call("s1", "delete_file");
        var rejection = ToolApprovalDecision.Reject("reviewer", "no") with { Scope = ApprovalScope.SessionAlways };

        await memory.RecordDecisionAsync(call, rejection, ct);

        Assert.That(await memory.TryGetGrantedDecisionAsync(call, ct), Is.Null);
    }

    [Test]
    public async Task AnUnknownSession_HasNoGrants()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = NewMemory();

        Assert.That(await memory.TryGetGrantedDecisionAsync(Call("nobody", "delete_file"), ct), Is.Null);
    }

    // ---------------------------------------------------------------- Scope matching

    [Test]
    public async Task SessionCall_MatchesOnlyTheSameToolWithTheSameArguments()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = NewMemory();
        await memory.RecordDecisionAsync(
            Call("s1", "delete_file", """{"name":"a"}"""),
            ToolApprovalDecision.Approve("reviewer", scope: ApprovalScope.SessionCall),
            ct);

        var same = await memory.TryGetGrantedDecisionAsync(Call("s1", "delete_file", """{"name":"a"}"""), ct);
        var otherArgs = await memory.TryGetGrantedDecisionAsync(Call("s1", "delete_file", """{"name":"b"}"""), ct);
        var otherTool = await memory.TryGetGrantedDecisionAsync(Call("s1", "move_file", """{"name":"a"}"""), ct);

        Assert.Multiple(() =>
        {
            Assert.That(same?.Status, Is.EqualTo(ToolApprovalStatus.Approved));
            Assert.That(same?.Scope, Is.EqualTo(ApprovalScope.SessionCall));
            Assert.That(same?.DecidedBy, Is.EqualTo("reviewer"));
            Assert.That(otherArgs, Is.Null);
            Assert.That(otherTool, Is.Null);
        });
    }

    [Test]
    public async Task SessionCall_ArgumentsMustMatchByteForByte()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = NewMemory();
        await memory.RecordDecisionAsync(
            Call("s1", "delete_file", """{"name":"a"}"""),
            ToolApprovalDecision.Approve(scope: ApprovalScope.SessionCall),
            ct);

        // Same JSON value, different whitespace: the grant is keyed on a hash of the exact text.
        var reformatted = await memory.TryGetGrantedDecisionAsync(Call("s1", "delete_file", """{ "name": "a" }"""), ct);

        TestContext.Out.WriteLine($"Reformatted arguments matched: {reformatted is not null}");
        Assert.That(reformatted, Is.Null);
    }

    [Test]
    public async Task SessionTool_MatchesTheToolWithAnyArguments_ButNotOtherTools()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = NewMemory();
        await memory.RecordDecisionAsync(
            Call("s1", "delete_file"),
            ToolApprovalDecision.Approve(scope: ApprovalScope.SessionTool),
            ct);

        var anyArgs = await memory.TryGetGrantedDecisionAsync(Call("s1", "delete_file", """{"name":"zzz"}"""), ct);
        var otherTool = await memory.TryGetGrantedDecisionAsync(Call("s1", "move_file"), ct);

        Assert.That(anyArgs?.Scope, Is.EqualTo(ApprovalScope.SessionTool));
        Assert.That(otherTool, Is.Null);
    }

    [Test]
    public async Task ToolNames_MatchIgnoringCase()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = NewMemory();
        await memory.RecordDecisionAsync(Call("s1", "Delete_File"), ToolApprovalDecision.Approve(scope: ApprovalScope.SessionTool), ct);

        Assert.That(await memory.TryGetGrantedDecisionAsync(Call("s1", "delete_file"), ct), Is.Not.Null);
    }

    [Test]
    public async Task SessionAlways_MatchesEveryToolInTheSession()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = NewMemory();
        await memory.RecordDecisionAsync(Call("s1", "delete_file"), ToolApprovalDecision.Approve(scope: ApprovalScope.SessionAlways), ct);

        var other = await memory.TryGetGrantedDecisionAsync(Call("s1", "send_email", """{"to":"x"}"""), ct);

        Assert.That(other?.Scope, Is.EqualTo(ApprovalScope.SessionAlways));
    }

    [Test]
    public async Task WhenSeveralGrantsMatch_TheBroadestScopeIsReturned()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = NewMemory();
        var call = Call("s1", "delete_file");
        await memory.RecordDecisionAsync(call, ToolApprovalDecision.Approve("call", scope: ApprovalScope.SessionCall), ct);
        await memory.RecordDecisionAsync(call, ToolApprovalDecision.Approve("tool", scope: ApprovalScope.SessionTool), ct);

        var granted = await memory.TryGetGrantedDecisionAsync(call, ct);

        Assert.That(granted?.Scope, Is.EqualTo(ApprovalScope.SessionTool));
        Assert.That(granted?.DecidedBy, Is.EqualTo("tool"));
    }

    [Test]
    public async Task RecordingTheSameGrantAgain_ReplacesIt()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = NewMemory();
        var call = Call("s1", "delete_file");
        await memory.RecordDecisionAsync(call, ToolApprovalDecision.Approve("first", scope: ApprovalScope.SessionTool), ct);
        await memory.RecordDecisionAsync(call, ToolApprovalDecision.Approve("second", "renewed", ApprovalScope.SessionTool), ct);

        var granted = await memory.TryGetGrantedDecisionAsync(call, ct);

        Assert.That(granted?.DecidedBy, Is.EqualTo("second"));
        Assert.That(granted?.Reason, Is.EqualTo("renewed"));
    }

    [Test]
    public async Task AnEditedApproval_KeepsItsEditedArguments()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = NewMemory();
        var call = Call("s1", "delete_file");
        await memory.RecordDecisionAsync(
            call,
            ToolApprovalDecision.ApproveWithEdits("""{"name":"safe.txt"}""", scope: ApprovalScope.SessionCall),
            ct);

        var granted = await memory.TryGetGrantedDecisionAsync(call, ct);

        Assert.That(granted?.ModifiedArgumentsJson, Is.EqualTo("""{"name":"safe.txt"}"""));
    }

    // ---------------------------------------------------------------- Isolation, clearing and persistence

    [Test]
    public async Task Grants_AreIsolatedBetweenSessions()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = NewMemory();
        await memory.RecordDecisionAsync(Call("s1", "delete_file"), ToolApprovalDecision.Approve(scope: ApprovalScope.SessionAlways), ct);

        Assert.That(await memory.TryGetGrantedDecisionAsync(Call("s2", "delete_file"), ct), Is.Null);
    }

    [Test]
    public async Task ClearSession_RemovesThatSessionsGrantsOnly()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = NewMemory();
        await memory.RecordDecisionAsync(Call("s1", "delete_file"), ToolApprovalDecision.Approve(scope: ApprovalScope.SessionTool), ct);
        await memory.RecordDecisionAsync(Call("s2", "delete_file"), ToolApprovalDecision.Approve(scope: ApprovalScope.SessionTool), ct);

        await memory.ClearSessionAsync("s1", ct);

        Assert.That(await memory.TryGetGrantedDecisionAsync(Call("s1", "delete_file"), ct), Is.Null);
        Assert.That(await memory.TryGetGrantedDecisionAsync(Call("s2", "delete_file"), ct), Is.Not.Null);
    }

    [Test]
    public async Task ClearSession_OfAnUnknownSession_IsHarmless()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = NewMemory();

        await Assert.DoesNotThrowAsync(async () => await memory.ClearSessionAsync("nobody", ct));
    }

    [Test]
    public async Task Grants_SurviveANewInstanceOnTheSameFile()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using (var first = NewMemory())
            await first.RecordDecisionAsync(Call("s1", "delete_file"), ToolApprovalDecision.Approve("rev", scope: ApprovalScope.SessionTool), ct);

        using var second = NewMemory();
        var granted = await second.TryGetGrantedDecisionAsync(Call("s1", "delete_file"), ct);

        Assert.That(granted?.DecidedBy, Is.EqualTo("rev"));
    }

    [Test]
    public async Task AnInMemoryDatabase_WorksForTheLifetimeOfTheInstance()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var memory = new SqliteSessionApprovalMemory("Data Source=:memory:");
        await memory.RecordDecisionAsync(Call("s1", "delete_file"), ToolApprovalDecision.Approve(scope: ApprovalScope.SessionTool), ct);

        Assert.That(await memory.TryGetGrantedDecisionAsync(Call("s1", "delete_file"), ct), Is.Not.Null);
    }

    [Test]
    public async Task ArgumentValidation()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        Assert.Throws<ArgumentException>(() => _ = new SqliteSessionApprovalMemory(" "));
        using var memory = NewMemory();
        await Assert.CatchAsync<ArgumentNullException>(async () => await memory.RecordDecisionAsync(null!, ToolApprovalDecision.Approve(), ct));
        await Assert.CatchAsync<ArgumentNullException>(async () => await memory.RecordDecisionAsync(Call("s1", "t"), null!, ct));
        await Assert.CatchAsync<ArgumentNullException>(async () => await memory.TryGetGrantedDecisionAsync(null!, ct));
        await Assert.CatchAsync<ArgumentException>(async () => await memory.ClearSessionAsync(" ", ct));
    }

    // ---------------------------------------------------------------- Through the runtime

    /// <summary>A policy that approves with a fixed scope and counts how often it is asked.</summary>
    private sealed class CountingPolicy(ApprovalScope scope) : IToolApprovalPolicy
    {
        public int Asked;

        public ValueTask<ToolApprovalDecision> DecideAsync(ToolApprovalRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Asked);
            return ValueTask.FromResult(ToolApprovalDecision.Approve("policy", scope: scope));
        }
    }

    private IAgentSession Agent(ScriptedTool tool, IToolApprovalPolicy policy, ISessionApprovalMemory memory, string sessionId) =>
        ToolPolicyKit.Session(
            new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("delete_file", 1)),
            new ChatClientRuntimeOptions(),
            [
                new ToolsFeature(tool),
                new ServiceFeature<IToolApprovalPolicy>(policy),
                new ServiceFeature<ISessionApprovalMemory>(memory),
            ],
            sessionId: sessionId);

    [Test]
    public async Task Runtime_ASessionGrant_SkipsThePolicyOnLaterTurns_EvenAfterARestart()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Returning("delete_file", "deleted");
        var policy = new CountingPolicy(ApprovalScope.SessionTool);

        using (var memory = NewMemory())
            await Agent(tool, policy, memory, "session-1").InvokeAsync(AgentTestKit.UserMessage("Delete."), ct);

        using (var restarted = NewMemory())
            await Agent(tool, policy, restarted, "session-1").InvokeAsync(AgentTestKit.UserMessage("Delete again."), ct);

        Assert.Multiple(() =>
        {
            Assert.That(tool.Calls, Is.EqualTo(2));
            Assert.That(policy.Asked, Is.EqualTo(1), "The policy was asked again despite a stored session grant.");
        });
    }

    [Test]
    public async Task Runtime_AOnceApproval_AsksThePolicyEveryTime()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Returning("delete_file", "deleted");
        var policy = new CountingPolicy(ApprovalScope.Once);
        using var memory = NewMemory();

        await Agent(tool, policy, memory, "session-1").InvokeAsync(AgentTestKit.UserMessage("Delete."), ct);
        await Agent(tool, policy, memory, "session-1").InvokeAsync(AgentTestKit.UserMessage("Delete again."), ct);

        Assert.That(policy.Asked, Is.EqualTo(2));
    }

    [Test]
    public async Task Runtime_AGrantInOneSession_DoesNotApproveAnotherSession()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Returning("delete_file", "deleted");
        var policy = new CountingPolicy(ApprovalScope.SessionAlways);
        using var memory = NewMemory();

        await Agent(tool, policy, memory, "session-1").InvokeAsync(AgentTestKit.UserMessage("Delete."), ct);
        await Agent(tool, policy, memory, "session-2").InvokeAsync(AgentTestKit.UserMessage("Delete."), ct);

        Assert.That(policy.Asked, Is.EqualTo(2));
    }
}
