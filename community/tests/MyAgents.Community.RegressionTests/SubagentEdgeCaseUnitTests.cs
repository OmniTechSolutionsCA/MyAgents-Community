using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Core;

namespace MyAgents.Tests;

/// <summary>Positive, negative and edge-case tests for the hierarchical subagent dispatcher and its tools.</summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class SubagentEdgeCaseUnitTests
{
    private static AgentDefinition Def(string name, params IAgentFeature[] features) => new(name, features, name + " agent", []);

    private static IAgentSessionFactory Factory(IChatClient chat) =>
        AgentTestKit.CreateSessionFactory(chat, new ServiceCollection().BuildServiceProvider());

    private static HierarchicalSubagentDispatcher Dispatcher(IChatClient chat, SubagentOrchestratorOptions? options = null, params AgentDefinition[] defs) =>
        new(Factory(chat), defs.Length == 0 ? [Def("researcher")] : defs, options);

    private static async Task<SubagentResult> WaitForEndAsync(ISubagentDispatcher d, string taskId, TimeSpan within, CancellationToken ct)
    {
        SubagentResult? r = null;
        var deadline = DateTimeOffset.UtcNow + within;
        while (DateTimeOffset.UtcNow < deadline)
        {
            r = await d.GetTaskResultAsync(taskId, ct);
            if (r is { Status: SubagentExecutionState.Completed or SubagentExecutionState.Failed or SubagentExecutionState.Canceled })
                return r;
            await Task.Delay(25, ct);
        }
        Assert.Fail($"Task '{taskId}' did not reach a final state within {within}. Last status: {r?.Status.ToString() ?? "not found"}.");
        return null!;
    }

    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    // ---------- construction and lookup ----------

    [Test]
    public void Constructor_RejectsNullArguments()
    {
        var f = Factory(new ScriptedChatClient(_ => ""));
        Assert.Throws<ArgumentNullException>(() => _ = new HierarchicalSubagentDispatcher(null!, []));
        Assert.Throws<ArgumentNullException>(() => _ = new HierarchicalSubagentDispatcher(f, null!));
    }

    [Test]
    public void Constructor_DuplicateNamesDifferingOnlyByCase_Throw()
    {
        var f = Factory(new ScriptedChatClient(_ => ""));
        Assert.Throws<ArgumentException>(() => _ = new HierarchicalSubagentDispatcher(f, [Def("coder"), Def("CODER")]));
    }

    [Test]
    public void Lookup_IsCaseInsensitive_AndUnknownIsNull()
    {
        using var d = Dispatcher(new ScriptedChatClient(_ => ""), null, Def("researcher"), Def("coder"));
        Assert.That(d.GetAvailableSubagentNames(), Is.EquivalentTo(new[] { "researcher", "coder" }));
        Assert.That(d.GetSubagentDefinition("RESEARCHER")?.Name, Is.EqualTo("researcher"));
        Assert.That(d.GetSubagentDefinition("writer"), Is.Null);
        Assert.Throws<ArgumentNullException>(() => d.GetSubagentDefinition(null!));
    }

    [Test]
    public void EmptyRegistration_HasNoNames()
    {
        using var d = new HierarchicalSubagentDispatcher(Factory(new ScriptedChatClient(_ => "")), []);
        Assert.That(d.GetAvailableSubagentNames(), Is.Empty);
    }

    // ---------- delegate ----------

    [Test]
    public async Task Delegate_TargetNameIsCaseInsensitive()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => "ok"));
        var r = await d.DelegateAsync(new SubagentTask("t", "RESEARCHER", "go"), ct);
        Assert.That(r.Status, Is.EqualTo(SubagentExecutionState.Completed), r.ErrorMessage);
        Assert.That(r.TargetAgentName, Is.EqualTo("RESEARCHER"));
        Assert.That(r.TaskId, Is.EqualTo("t"));
    }

    [Test]
    public async Task Delegate_NullTask_Throws()
    {
        using var d = Dispatcher(new ScriptedChatClient(_ => ""));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await d.DelegateAsync(null!));
    }

    [Test]
    public async Task Delegate_InitialContextComesBeforeTheInstructions()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        List<string> seen = [];
        var chat = ScriptedChatClient.FromMessages(ms => { seen.AddRange(ms.Where(m => m.Role == ChatRole.User).Select(m => m.Text)); return "done"; });
        using var d = Dispatcher(chat);

        var ctx = new[] { AgentMessage.FromText("user", "CONTEXT-1"), AgentMessage.FromText("user", "CONTEXT-2") };
        var r = await d.DelegateAsync(new SubagentTask("t", "researcher", "INSTRUCTIONS", InitialContext: ctx), ct);

        Assert.That(r.Status, Is.EqualTo(SubagentExecutionState.Completed), r.ErrorMessage);
        Assert.That(seen, Is.EqualTo(new[] { "CONTEXT-1", "CONTEXT-2", "INSTRUCTIONS" }));
    }

    [Test]
    public async Task Delegate_EachCallGetsAFreshIsolatedSession()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => "ok");
        using var d = Dispatcher(chat);
        await d.DelegateAsync(new SubagentTask("a", "researcher", "first"), ct);
        await d.DelegateAsync(new SubagentTask("b", "researcher", "second"), ct);
        Assert.That(chat.MessageCounts[1], Is.EqualTo(chat.MessageCounts[0]),
            "The second delegation saw history from the first.");
    }

    [Test]
    public async Task Delegate_ModelFailure_IsReportedAsFailedNotThrown()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => throw new InvalidOperationException("model exploded")));
        var r = await d.DelegateAsync(new SubagentTask("t", "researcher", "go"), ct);
        Assert.That(r.Status, Is.EqualTo(SubagentExecutionState.Failed));
        Assert.That(r.ErrorMessage, Does.Contain("model exploded"));
        Assert.That(r.FinalOutput, Is.Null);
        Assert.That(r.OutputMessages, Is.Empty);
    }

    [Test]
    public async Task Delegate_TaskTimeout_IsReportedAsFailedWithTimeoutMessage()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new BlockingChatClient());
        var r = await d.DelegateAsync(new SubagentTask("t", "researcher", "go", Timeout: TimeSpan.FromMilliseconds(150)), ct);
        Assert.That(r.Status, Is.EqualTo(SubagentExecutionState.Failed));
        Assert.That(r.ErrorMessage, Does.Contain("timed out"));
    }

    [Test]
    public async Task Delegate_DefaultTimeoutOption_AppliesWhenTaskHasNone()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new BlockingChatClient(), new SubagentOrchestratorOptions { DefaultTimeout = TimeSpan.FromMilliseconds(150) });
        var r = await d.DelegateAsync(new SubagentTask("t", "researcher", "go"), ct);
        Assert.That(r.Status, Is.EqualTo(SubagentExecutionState.Failed));
        Assert.That(r.ErrorMessage, Does.Contain("timed out"));
    }

    [Test]
    public async Task Delegate_CallerCancellation_IsReportedAsCanceled()
    {
        using var d = Dispatcher(new BlockingChatClient());
        using var cts = new CancellationTokenSource(150);
        var r = await d.DelegateAsync(new SubagentTask("t", "researcher", "go"), cts.Token);
        Assert.That(r.Status, Is.EqualTo(SubagentExecutionState.Canceled));
    }

    [TestCase(1, 1, true)]
    [TestCase(1, 2, false)]
    [TestCase(0, 1, false)]
    [TestCase(5, 5, true)]
    public async Task Delegate_DepthLimitIsInclusive(int max, int depth, bool allowed)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => "ok"), new SubagentOrchestratorOptions { MaxDelegationDepth = max });
        var task = new SubagentTask("t", "researcher", "go", CurrentDepth: depth);
        if (allowed)
        {
            Assert.That((await d.DelegateAsync(task, ct)).Status, Is.EqualTo(SubagentExecutionState.Completed));
        }
        else
        {
            var ex = await Assert.ThrowsAsync<MaxDelegationDepthExceededException>(async () => await d.DelegateAsync(task, ct));
            Assert.That(ex!.CurrentDepth, Is.EqualTo(depth));
            Assert.That(ex.MaxDepth, Is.EqualTo(max));
            Assert.That(ex, Is.InstanceOf<InvalidOperationException>());
        }
    }

    [Test]
    public async Task Delegate_DepthIsCheckedBeforeTheTargetName()
    {
        using var d = Dispatcher(new ScriptedChatClient(_ => "ok"));
        await Assert.ThrowsAsync<MaxDelegationDepthExceededException>(async () =>
            await d.DelegateAsync(new SubagentTask("t", "nobody", "go", CurrentDepth: 99)));
    }

    // ---------- session ids ----------

    [TestCase(true, "parent-1", "parent-1:sub:researcher:t1")]
    [TestCase(false, "parent-1", "sub:researcher:t1")]
    [TestCase(true, null, "sub:researcher:t1")]
    [TestCase(true, "  ", "sub:researcher:t1")]
    public async Task ChildSessionId_FollowsThePrefixOption(bool prefix, string? parent, string expected)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var factory = new CapturingFactory(Factory(new ScriptedChatClient(_ => "ok")));
        using var d = new HierarchicalSubagentDispatcher(factory, [Def("researcher")], new SubagentOrchestratorOptions { PrefixSubagentSessionId = prefix });
        await d.DelegateAsync(new SubagentTask("t1", "researcher", "go", ParentSessionId: parent), ct);
        Assert.That(factory.SessionIds, Is.EqualTo(new[] { expected }));
    }

    // ---------- streaming ----------

    [Test]
    public async Task Streaming_YieldsTheSubagentOutput()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => "streamed answer"));
        var text = "";
        var chunks = 0;
        await foreach (var c in d.DelegateStreamingAsync(new SubagentTask("t", "researcher", "go"), ct))
        {
            chunks++;
            text += AgentTestKit.AssistantText(c);
        }
        Assert.That(chunks, Is.GreaterThan(0));
        Assert.That(text, Does.Contain("streamed answer"));
    }

    [Test]
    public async Task Streaming_UnknownTargetAndExcessDepth_Throw()
    {
        using var d = Dispatcher(new ScriptedChatClient(_ => "x"));
        await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
        {
            await foreach (var _ in d.DelegateStreamingAsync(new SubagentTask("t", "nobody", "go"))) { }
        });
        await Assert.ThrowsAsync<MaxDelegationDepthExceededException>(async () =>
        {
            await foreach (var _ in d.DelegateStreamingAsync(new SubagentTask("t", "researcher", "go", CurrentDepth: 4))) { }
        });
    }

    // ---------- fork ----------

    [Test]
    public async Task Fork_BlankTaskId_GetsAGeneratedPollableId()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => "bg"));
        var h = await d.ForkAsync(new SubagentTask("", "researcher", "go"), ct);
        Assert.That(h.TaskId, Is.Not.Empty);
        Assert.That(h.Status, Is.EqualTo(SubagentExecutionState.Running));
        var r = await WaitForEndAsync(d, h.TaskId, TimeSpan.FromSeconds(10), ct);
        Assert.That(r.FinalOutput, Is.EqualTo("bg"));
        Assert.That(r.TaskId, Is.EqualTo(h.TaskId));
    }

    [Test]
    public async Task Fork_TaskIdLookupIsCaseInsensitive()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => "bg"));
        await d.ForkAsync(new SubagentTask("MiXeD", "researcher", "go"), ct);
        var r = await WaitForEndAsync(d, "mixed", TimeSpan.FromSeconds(10), ct);
        Assert.That(r.Status, Is.EqualTo(SubagentExecutionState.Completed));
    }

    [Test]
    public async Task Fork_InFlightTaskReportsRunning()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new BlockingChatClient());
        await d.ForkAsync(new SubagentTask("slow", "researcher", "go"), ct);
        await Task.Delay(100, ct);
        var r = await d.GetTaskResultAsync("slow", ct);
        Assert.That(r, Is.Not.Null);
        Assert.That(r!.Status, Is.EqualTo(SubagentExecutionState.Running));
        Assert.That(r.FinalOutput, Is.Null);
    }

    [Test]
    public async Task Fork_ModelFailure_EndsAsFailed()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => throw new InvalidOperationException("boom")));
        await d.ForkAsync(new SubagentTask("f", "researcher", "go"), ct);
        var r = await WaitForEndAsync(d, "f", TimeSpan.FromSeconds(10), ct);
        Assert.That(r.Status, Is.EqualTo(SubagentExecutionState.Failed));
        Assert.That(r.ErrorMessage, Does.Contain("boom"));
    }

    [Test]
    public async Task Fork_UnknownTarget_EndsAsFailed()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => "x"));
        await d.ForkAsync(new SubagentTask("u", "nobody", "go"), ct);
        var r = await WaitForEndAsync(d, "u", TimeSpan.FromSeconds(5), ct);
        Assert.That(r.Status, Is.EqualTo(SubagentExecutionState.Failed));
    }

    [Test]
    public async Task Fork_ExcessDepth_EndsAsFailed()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => "x"));
        await d.ForkAsync(new SubagentTask("deep", "researcher", "go", CurrentDepth: 10), ct);
        var r = await WaitForEndAsync(d, "deep", TimeSpan.FromSeconds(5), ct);
        Assert.That(r.Status, Is.EqualTo(SubagentExecutionState.Failed));
    }

    [Test]
    public async Task Cancel_RunningFork_EndsAsCanceled()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new BlockingChatClient());
        await d.ForkAsync(new SubagentTask("c", "researcher", "go"), ct);
        await Task.Delay(50, ct);
        Assert.That(await d.CancelTaskAsync("c", ct), Is.True);
        var r = await WaitForEndAsync(d, "c", TimeSpan.FromSeconds(5), ct);
        Assert.That(r.Status, Is.EqualTo(SubagentExecutionState.Canceled));
    }

    [Test]
    public async Task Cancel_UnknownTask_ReturnsFalse_AndNullIdThrows()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => "x"));
        Assert.That(await d.CancelTaskAsync("nope", ct), Is.False);
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await d.CancelTaskAsync(null!, ct));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await d.GetTaskResultAsync(null!, ct));
    }

    [Test]
    public async Task Cancel_AfterCompletion_KeepsTheCompletedResult()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => "finished"));
        await d.ForkAsync(new SubagentTask("done", "researcher", "go"), ct);
        await WaitForEndAsync(d, "done", TimeSpan.FromSeconds(10), ct);
        await d.CancelTaskAsync("done", ct);
        var r = await d.GetTaskResultAsync("done", ct);
        Assert.That(r!.Status, Is.EqualTo(SubagentExecutionState.Completed));
        Assert.That(r.FinalOutput, Is.EqualTo("finished"));
    }

    [Test]
    public async Task Dispose_ForgetsBackgroundTasks()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var d = Dispatcher(new BlockingChatClient());
        await d.ForkAsync(new SubagentTask("x", "researcher", "go"), ct);
        d.Dispose();
        Assert.That(await d.GetTaskResultAsync("x", ct), Is.Null);
    }

    // ---------- tools ----------

    [Test]
    public void Tools_HaveStableNamesAndValidSchemas()
    {
        using var d = Dispatcher(new ScriptedChatClient(_ => "x"));
        var tools = new MyAgents.Core.Tools.ITool[] { new DelegateToSubagentTool(d), new ForkSubagentTool(d), new GetSubagentTaskStatusTool(d) };
        Assert.That(tools.Select(t => t.Name), Is.EqualTo(new[] { "delegate_to_subagent", "fork_subagent", "get_subagent_task_status" }));
        foreach (var t in tools)
        {
            var schema = Json(t.ParametersSchemaJson!);
            Assert.That(schema.GetProperty("type").GetString(), Is.EqualTo("object"), t.Name);
            Assert.That(schema.GetProperty("required").GetArrayLength(), Is.GreaterThan(0), t.Name);
        }
        Assert.Throws<ArgumentNullException>(() => _ = new DelegateToSubagentTool(null!));
        Assert.Throws<ArgumentNullException>(() => _ = new ForkSubagentTool(null!));
        Assert.Throws<ArgumentNullException>(() => _ = new GetSubagentTaskStatusTool(null!));
        Assert.Throws<ArgumentNullException>(() => _ = new SubagentDelegationFeature(null!));
    }

    [Test]
    public async Task DelegateTool_ReturnsCompletedJsonWithOutput()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => "TOOL-OUT"));
        var json = Json(await new DelegateToSubagentTool(d).InvokeAsync("""{"target_agent":"researcher","instructions":"go"}""", ct));
        Assert.That(json.GetProperty("status").GetString(), Is.EqualTo("completed"));
        Assert.That(json.GetProperty("output").GetString(), Is.EqualTo("TOOL-OUT"));
        Assert.That(json.GetProperty("task_id").GetString(), Is.Not.Empty);
    }

    [TestCase("""{"target_agent":"","instructions":"go"}""")]
    [TestCase("""{"target_agent":"researcher","instructions":"   "}""")]
    [TestCase("""{"target_agent":"researcher"}""")]
    [TestCase("not json")]
    [TestCase("""{"target_agent":"nobody","instructions":"go"}""")]
    public async Task DelegateTool_BadInput_ReturnsErrorJsonWithoutCallingTheModel(string args)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => "x");
        using var d = Dispatcher(chat);
        var json = Json(await new DelegateToSubagentTool(d).InvokeAsync(args, ct));
        Assert.That(json.GetProperty("status").GetString(), Is.EqualTo("error"));
        Assert.That(json.GetProperty("error").GetString(), Is.Not.Empty);
        Assert.That(chat.Calls, Is.Zero);
    }

    [Test]
    public async Task ForkAndStatusTools_RoundTrip()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => "FORKED"));
        var fork = Json(await new ForkSubagentTool(d).InvokeAsync("""{"target_agent":"researcher","instructions":"go"}""", ct));
        Assert.That(fork.GetProperty("status").GetString(), Is.EqualTo("running"));
        var id = fork.GetProperty("task_id").GetString()!;

        await WaitForEndAsync(d, id, TimeSpan.FromSeconds(10), ct);
        var status = Json(await new GetSubagentTaskStatusTool(d).InvokeAsync(JsonSerializer.Serialize(new { task_id = id }), ct));
        Assert.That(status.GetProperty("status").GetString(), Is.EqualTo("completed"));
        Assert.That(status.GetProperty("output").GetString(), Is.EqualTo("FORKED"));
    }

    [Test]
    public async Task StatusTool_UnknownAndBlankIds()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => "x"));
        var tool = new GetSubagentTaskStatusTool(d);
        Assert.That(Json(await tool.InvokeAsync("""{"task_id":"nope"}""", ct)).GetProperty("status").GetString(), Is.EqualTo("not_found"));
        Assert.That(Json(await tool.InvokeAsync("""{"task_id":""}""", ct)).GetProperty("status").GetString(), Is.EqualTo("error"));
        Assert.That(Json(await tool.InvokeAsync("{}", ct)).GetProperty("status").GetString(), Is.EqualTo("error"));
    }

    [Test]
    public async Task ForkTool_BadInput_ReturnsErrorJson()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var d = Dispatcher(new ScriptedChatClient(_ => "x"));
        var json = Json(await new ForkSubagentTool(d).InvokeAsync("""{"target_agent":"researcher","instructions":""}""", ct));
        Assert.That(json.GetProperty("status").GetString(), Is.EqualTo("error"));
    }

    // ---------- end to end through a parent agent ----------

    [Test]
    public async Task ParentAgent_DelegatesThroughTheToolAndUsesTheResult()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedToolCallClient(ms =>
        {
            var lastUser = ms.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
            if (lastUser == "CHILD-JOB") return ScriptedToolCallClient.Text("CHILD-OUT");
            var results = ScriptedToolCallClient.ToolResultTexts(ms);
            return results.Count == 0
                ? ScriptedToolCallClient.ToolCall("c1", "delegate_to_subagent", new Dictionary<string, object?> { ["target_agent"] = "researcher", ["instructions"] = "CHILD-JOB" })
                : ScriptedToolCallClient.Text("PARENT saw " + results[0]);
        });
        using var d = new HierarchicalSubagentDispatcher(Factory(chat), [Def("researcher")]);
        await using var parent = AgentTestKit.CreateSession(chat, "parent", [new SubagentDelegationFeature(d)]);

        var turn = await parent.InvokeAsync(AgentTestKit.UserMessage("Do the work."), ct);

        Assert.That(AgentTestKit.AssistantText(turn), Does.Contain("CHILD-OUT"));
    }

    [Test]
    public async Task ToolDelegation_IsStoppedByTheDepthGuard()
    {
        // A subagent that always delegates to itself through the tool. The depth guard
        // (MaxDelegationDepth = 3) should end the chain after a few levels.
        var ct = TestContext.CurrentContext.CancellationToken;
        var lazy = new LazyDispatcher();
        var levels = 0;
        var chat = new ScriptedToolCallClient(ms =>
        {
            var results = ScriptedToolCallClient.ToolResultTexts(ms);
            if (results.Count > 0) return ScriptedToolCallClient.Text("unwound");
            if (Interlocked.Increment(ref levels) > 12) return ScriptedToolCallClient.Text("safety stop");
            return ScriptedToolCallClient.ToolCall("c", "delegate_to_subagent", new Dictionary<string, object?> { ["target_agent"] = "looper", ["instructions"] = "again" });
        });
        using var d = new HierarchicalSubagentDispatcher(Factory(chat), [Def("looper", new SubagentDelegationFeature(lazy))]);
        lazy.Inner = d;

        var r = await d.DelegateAsync(new SubagentTask("root", "looper", "start"), ct);

        Assert.That(r.Status, Is.EqualTo(SubagentExecutionState.Completed), r.ErrorMessage);
        Assert.That(levels, Is.LessThanOrEqualTo(4),
            $"The self-delegating subagent nested {levels} levels; the depth guard (max 3) never stopped it.");
    }

    [Test]
    public async Task ForkTool_IsStoppedByTheDepthGuard()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var lazy = new LazyDispatcher();
        var levels = 0;
        var chat = new ScriptedToolCallClient(ms =>
        {
            var results = ScriptedToolCallClient.ToolResultTexts(ms);
            if (results.Count > 0) return ScriptedToolCallClient.Text(results[0]);
            if (Interlocked.Increment(ref levels) > 8) return ScriptedToolCallClient.Text("safety stop");
            return ScriptedToolCallClient.ToolCall("c", "fork_subagent", new Dictionary<string, object?> { ["target_agent"] = "looper", ["instructions"] = "again" });
        });
        using var d = new HierarchicalSubagentDispatcher(
            Factory(chat),
            [Def("looper", new SubagentDelegationFeature(lazy))],
            new SubagentOrchestratorOptions { MaxDelegationDepth = 2 });
        lazy.Inner = d;

        var handle = await d.ForkAsync(new SubagentTask("root", "looper", "start", CurrentDepth: 1), ct);
        var r = await WaitForEndAsync(d, handle.TaskId, TimeSpan.FromSeconds(5), ct);

        Assert.That(r.Status, Is.EqualTo(SubagentExecutionState.Completed), r.ErrorMessage);
        Assert.That(levels, Is.LessThanOrEqualTo(2),
            $"The self-forking subagent nested {levels} levels; the depth guard (max 2) never stopped it.");
    }

    [Test]
    public async Task ToolDelegation_PrefixesNestedChildSessionIds()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var lazy = new LazyDispatcher();
        var chat = new ScriptedToolCallClient(ms =>
        {
            var results = ScriptedToolCallClient.ToolResultTexts(ms);
            if (results.Count > 0) return ScriptedToolCallClient.Text("done");
            return ScriptedToolCallClient.ToolCall("c", "delegate_to_subagent", new Dictionary<string, object?> { ["target_agent"] = "child", ["instructions"] = "step" });
        });
        var childChat = new ScriptedChatClient(_ => "child done");
        var seenSessions = new List<string>();
        var innerFactory = Factory(chat);
        var recordingFactory = new RecordingSessionFactory(innerFactory, seenSessions);

        using var d = new HierarchicalSubagentDispatcher(
            recordingFactory,
            [Def("parent", new SubagentDelegationFeature(lazy)), Def("child")],
            new SubagentOrchestratorOptions { MaxDelegationDepth = 3, PrefixSubagentSessionId = true });
        lazy.Inner = d;

        var r = await d.DelegateAsync(new SubagentTask("t1", "parent", "start", ParentSessionId: "root", CurrentDepth: 1), ct);
        Assert.That(r.Status, Is.EqualTo(SubagentExecutionState.Completed));
        Assert.That(seenSessions, Has.Count.EqualTo(2));
        Assert.That(seenSessions[0], Does.StartWith("root:sub:parent:"));
        Assert.That(seenSessions[1], Does.StartWith($"{seenSessions[0]}:sub:child:"));
    }

    private sealed class RecordingSessionFactory(IAgentSessionFactory inner, List<string> sessions) : IAgentSessionFactory
    {
        public IAgentSession CreateSession(string sessionId, AgentDefinition definition)
        {
            sessions.Add(sessionId);
            return inner.CreateSession(sessionId, definition);
        }
    }

    // ---------- DI ----------

    [Test]
    public async Task AddHierarchicalSubagents_RegistersDispatcherWithOptions()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var services = new ServiceCollection();
        services.AddSingleton(Factory(new ScriptedChatClient(_ => "di")));
        services.AddHierarchicalSubagents(b => b
            .AddSubagent(Def("researcher"))
            .ConfigureOptions(o => o.MaxDelegationDepth = 1));
        using var sp = services.BuildServiceProvider();

        var d = sp.GetRequiredService<ISubagentDispatcher>();
        Assert.That(d, Is.SameAs(sp.GetRequiredService<ISubagentDispatcher>()));
        Assert.That(d.GetAvailableSubagentNames(), Is.EqualTo(new[] { "researcher" }));
        Assert.That(sp.GetRequiredService<SubagentDelegationFeature>(), Is.Not.Null);
        Assert.That((await d.DelegateAsync(new SubagentTask("t", "researcher", "go", CurrentDepth: 1), ct)).FinalOutput, Is.EqualTo("di"));
        await Assert.ThrowsAsync<MaxDelegationDepthExceededException>(async () =>
            await d.DelegateAsync(new SubagentTask("t", "researcher", "go", CurrentDepth: 2), ct));
    }

    [Test]
    public void AddHierarchicalSubagents_NullArgumentsAndMissingFactory()
    {
        Assert.Throws<ArgumentNullException>(() => SubagentServiceExtensions.AddHierarchicalSubagents(null!, _ => { }));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddHierarchicalSubagents(null!));
        Assert.Throws<ArgumentNullException>(() => new SubagentOrchestratorBuilder().AddSubagent(null!));
        Assert.Throws<ArgumentNullException>(() => new SubagentOrchestratorBuilder().ConfigureOptions(null!));

        using var sp = new ServiceCollection().AddHierarchicalSubagents(b => b.AddSubagent(Def("r"))).BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<ISubagentDispatcher>());
    }

    [Test]
    public void Options_Defaults()
    {
        var o = new SubagentOrchestratorOptions();
        Assert.That(o.MaxDelegationDepth, Is.EqualTo(3));
        Assert.That(o.DefaultTimeout, Is.EqualTo(TimeSpan.FromMinutes(5)));
        Assert.That(o.PrefixSubagentSessionId, Is.True);
        Assert.That(new SubagentTask("t", "a", "i").CurrentDepth, Is.EqualTo(1));
    }

    // ---------- helpers ----------

    private sealed class BlockingChatClient : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class CapturingFactory(IAgentSessionFactory inner) : IAgentSessionFactory
    {
        public List<string> SessionIds { get; } = [];
        public IAgentSession CreateSession(string sessionId, AgentDefinition definition)
        {
            SessionIds.Add(sessionId);
            return inner.CreateSession(sessionId, definition);
        }
    }

    private sealed class LazyDispatcher : ISubagentDispatcher
    {
        public ISubagentDispatcher Inner { get; set; } = null!;
        public IReadOnlyList<string> GetAvailableSubagentNames() => Inner.GetAvailableSubagentNames();
        public AgentDefinition? GetSubagentDefinition(string agentName) => Inner.GetSubagentDefinition(agentName);
        public ValueTask<SubagentResult> DelegateAsync(SubagentTask task, CancellationToken cancellationToken = default) => Inner.DelegateAsync(task, cancellationToken);
        public IAsyncEnumerable<AgentTurnResult> DelegateStreamingAsync(SubagentTask task, CancellationToken cancellationToken = default) => Inner.DelegateStreamingAsync(task, cancellationToken);
        public ValueTask<SubagentTaskHandle> ForkAsync(SubagentTask task, CancellationToken cancellationToken = default) => Inner.ForkAsync(task, cancellationToken);
        public ValueTask<SubagentResult?> GetTaskResultAsync(string taskId, CancellationToken cancellationToken = default) => Inner.GetTaskResultAsync(taskId, cancellationToken);
        public ValueTask<bool> CancelTaskAsync(string taskId, CancellationToken cancellationToken = default) => Inner.CancelTaskAsync(taskId, cancellationToken);
    }
}
