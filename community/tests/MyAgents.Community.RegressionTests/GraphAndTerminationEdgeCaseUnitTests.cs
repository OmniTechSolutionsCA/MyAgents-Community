using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Core;
using MyAgents.Core.Workflows;

namespace MyAgents.Tests;

/// <summary>
/// Positive, negative and edge cases for <see cref="AgentGraph{TState}"/> (construction, routing, fan-out, Send,
/// subgraphs, streaming, history/resume, diagrams) and the termination conditions and their composition.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class GraphAndTerminationEdgeCaseUnitTests
{
    public sealed record S(int Count, string Log);

    private static readonly S Zero = new(0, "");

    private static IAgentSessionFactory Factory(IChatClient? chat = null) =>
        AgentTestKit.CreateSessionFactory(chat ?? new ScriptedChatClient(_ => "unused"), new ServiceCollection().BuildServiceProvider());

    private static AgentDefinition Def(string name) => new(name, [], name, []);

    /// <summary>A node that appends its name to the log and increments the count.</summary>
    private static GraphNodeDelegate<S> Step(string name) =>
        (state, _, _) => ValueTask.FromResult(state with { Count = state.Count + 1, Log = state.Log + name });

    private static AgentGraph<S> Graph(int maxIterations = 100, IGraphHistoryStore? history = null, params string[] nodes) =>
        new(Factory(), nodes.Select(Def), (_, next) => next, maxIterations, historyStore: history);

    // ================================================================ construction and validation

    [Test]
    public void Constructor_InvalidArguments_AreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => _ = new AgentGraph<S>(null!, [], (_, b) => b));
        Assert.Throws<ArgumentNullException>(() => _ = new AgentGraph<S>(Factory(), null!, (_, b) => b));
        Assert.Throws<ArgumentNullException>(() => _ = new AgentGraph<S>(Factory(), [], null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new AgentGraph<S>(Factory(), [], (_, b) => b, maxIterations: 0));
    }

    [Test]
    public void AddNode_ReservedEndName_AndBlankNames_AreRejected()
    {
        var graph = Graph();

        Assert.Throws<ArgumentException>(() => graph.AddNode(AgentGraph<S>.End, Step("x")));
        Assert.Throws(Is.InstanceOf<ArgumentException>(), () => graph.AddNode(" ", Step("x")));
        Assert.Throws<ArgumentNullException>(() => graph.AddNode("a", null!));
    }

    [Test]
    public void ANodeCannotHaveBothAConditionalAndAnUnconditionalEdge()
    {
        Assert.Throws<InvalidOperationException>(() => Graph().AddEdge("a", "b").AddConditionalEdge("a", _ => "b"));
        Assert.Throws<InvalidOperationException>(() => Graph().AddConditionalEdge("a", _ => "b").AddEdge("a", "b"));
    }

    [Test]
    public void FanOut_NeedsTwoNodes_AndOnlyOneFanOutPerNode()
    {
        Assert.Throws<ArgumentException>(() => Graph().AddFanOutEdge("a", "b"));
        Assert.Throws<InvalidOperationException>(() => Graph().AddFanOutEdge("a", "b", "c").AddFanOutEdge("a", "d", "e"));
        Assert.Throws<InvalidOperationException>(() => Graph().AddSendEdge("a", _ => []).AddSendEdge("a", _ => []));
    }

    [Test]
    public async Task Run_UnknownStartNode_OrEdgeToAnUnknownNode_FailsBeforeAnyNodeRuns()
    {
        var ran = 0;
        var graph = Graph(nodes: ["a"]).AddNode("a", (s, _, _) => { ran++; return ValueTask.FromResult(s); }).AddEdge("a", "ghost");

        await Assert.ThatAsync(async () => await graph.RunAsync("missing", Zero, []), Throws.InvalidOperationException);
        await Assert.ThatAsync(async () => await graph.RunAsync("a", Zero, []), Throws.InvalidOperationException.With.Message.Contains("ghost"));
        Assert.That(ran, Is.Zero);
    }

    [Test]
    public async Task Run_FanOutToAnUnknownNode_FailsBeforeAnyNodeRuns()
    {
        var graph = Graph(nodes: ["a"]).AddNode("a", Step("a")).AddFanOutEdge("a", "b", "c");

        await Assert.ThatAsync(async () => await graph.RunAsync("a", Zero, []), Throws.InvalidOperationException.With.Message.Contains("b"));
    }

    [Test]
    public async Task Run_NodeWithoutAnAgentDefinition_FailsWhenReached()
    {
        var graph = Graph(nodes: ["a"]).AddNode("a", Step("a")).AddEdge("a", "b").AddNode("b", Step("b"));

        await Assert.ThatAsync(async () => await graph.RunAsync("a", Zero, []),
            Throws.InvalidOperationException.With.Message.Contains("No AgentDefinition registered for node 'b'"));
    }

    /// <summary>Records what happens when a conditional router names a node that was never added.</summary>
    [Test]
    public async Task Run_ConditionalRouteToAnUnknownNode_Throws()
    {
        var graph = Graph(nodes: ["a"]).AddNode("a", Step("a")).AddConditionalEdge("a", _ => "nowhere");

        var error = await Assert.CatchAsync(async () => await graph.RunAsync("a", Zero, []));
        TestContext.Out.WriteLine($"{error?.GetType().Name}: {error?.Message}");
        Assert.That(error, Is.Not.Null);
    }

    // ================================================================ routing

    [Test]
    public async Task Run_NodeWithNoOutgoingEdge_EndsImplicitlyAsCompleted()
    {
        var graph = Graph(nodes: ["a"]).AddNode("a", Step("a"));

        var result = await graph.RunAsync("a", Zero, []);

        Assert.That(result.Reason, Is.EqualTo(GraphRunReason.Completed));
        Assert.That(result.IterationsExecuted, Is.EqualTo(1));
    }

    [Test]
    public async Task Run_FollowsUnconditionalEdgesInOrder()
    {
        var graph = Graph(nodes: ["a", "b", "c"])
            .AddNode("a", Step("a")).AddNode("b", Step("b")).AddNode("c", Step("c"))
            .AddEdge("a", "b").AddEdge("b", "c").AddEdge("c", AgentGraph<S>.End);

        var result = await graph.RunAsync("a", Zero, []);

        Assert.That(result.FinalState.Log, Is.EqualTo("abc"));
        Assert.That(result.IterationsExecuted, Is.EqualTo(3));
    }

    [Test]
    public async Task Run_ReAddingANodeOrEdge_ReplacesThePreviousOne()
    {
        var graph = Graph(nodes: ["a", "b", "c"])
            .AddNode("a", Step("x")).AddNode("a", Step("a")).AddNode("b", Step("b")).AddNode("c", Step("c"))
            .AddEdge("a", "b").AddEdge("a", "c");

        var result = await graph.RunAsync("a", Zero, []);

        Assert.That(result.FinalState.Log, Is.EqualTo("ac"));
    }

    [Test]
    public async Task Run_MergeFoldsEachNodesOutputIntoTheAccumulatedState()
    {
        var graph = new AgentGraph<S>(Factory(), [Def("a"), Def("b")], (acc, next) => acc with { Count = acc.Count + next.Count, Log = acc.Log + next.Log })
            .AddNode("a", (_, _, _) => ValueTask.FromResult(new S(10, "A")))
            .AddNode("b", (_, _, _) => ValueTask.FromResult(new S(5, "B")))
            .AddEdge("a", "b");

        var result = await graph.RunAsync("a", new S(1, "start-"), []);

        Assert.That(result.FinalState, Is.EqualTo(new S(16, "start-AB")));
    }

    [Test]
    public async Task Run_ANodeFailure_Propagates_AndLaterNodesDoNotRun()
    {
        var bRan = false;
        var graph = Graph(nodes: ["a", "b"])
            .AddNode("a", (_, _, _) => throw new InvalidOperationException("node a broke"))
            .AddNode("b", (s, _, _) => { bRan = true; return ValueTask.FromResult(s); })
            .AddEdge("a", "b");

        await Assert.ThatAsync(async () => await graph.RunAsync("a", Zero, []), Throws.InvalidOperationException.With.Message.EqualTo("node a broke"));
        Assert.That(bRan, Is.False);
    }

    [Test]
    public async Task Run_CancellationBetweenNodes_Stops()
    {
        using var cts = new CancellationTokenSource();
        var graph = Graph(nodes: ["a"])
            .AddNode("a", (s, _, _) => { if (s.Count == 2) cts.Cancel(); return ValueTask.FromResult(s with { Count = s.Count + 1 }); })
            .AddConditionalEdge("a", _ => "a");

        await Assert.ThatAsync(async () => await graph.RunAsync("a", Zero, [], null, cts.Token), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task Run_EachNodeInvocationGetsAFreshSession()
    {
        var ids = new List<string>();
        var graph = Graph(nodes: ["a"])
            .AddNode("a", (s, session, _) => { ids.Add(session.SessionId); return ValueTask.FromResult(s with { Count = s.Count + 1 }); })
            .AddConditionalEdge("a", s => s.Count < 3 ? "a" : AgentGraph<S>.End);

        await graph.RunAsync("a", Zero, []);

        Assert.That(ids, Has.Count.EqualTo(3));
        Assert.That(ids.Distinct().Count(), Is.EqualTo(3));
        Assert.That(ids, Is.All.StartsWith("graph-a-"));
    }

    /// <summary>
    /// <c>initialMessages</c> is documented as "Messages provided to every node's first invocation". A node that
    /// invokes its agent should therefore have those messages in what the model receives.
    /// </summary>
    [Test]
    public async Task Run_InitialMessages_ReachTheNodesAgent()
    {
        var seen = new List<string>();
        var chat = ScriptedChatClient.FromMessages(messages => { seen.AddRange(messages.Select(m => m.Text)); return "ok"; });
        var graph = new AgentGraph<S>(Factory(chat), [Def("writer")], (_, b) => b)
            .AddNode("writer", async (s, session, ct) =>
            {
                await session.InvokeAsync(AgentTestKit.UserMessage("node instruction"), ct);
                return s;
            });

        await graph.RunAsync("writer", Zero, AgentTestKit.UserMessage("INITIAL-REQUEST"));

        Assert.That(seen, Has.Some.Contains("INITIAL-REQUEST"), "The graph's initial messages never reached the node's agent.");
    }

    // ================================================================ iteration limit

    [Test]
    public async Task MaxIterations_One_RunsExactlyOneNode()
    {
        var graph = Graph(maxIterations: 1, nodes: ["a", "b"]).AddNode("a", Step("a")).AddNode("b", Step("b")).AddEdge("a", "b");

        var result = await graph.RunAsync("a", Zero, []);

        Assert.That(result.Reason, Is.EqualTo(GraphRunReason.MaxIterationsReached));
        Assert.That(result.FinalState.Log, Is.EqualTo("a"));
    }

    [Test]
    public async Task MaxIterations_ExactlyEnoughForTheGraph_Completes()
    {
        var graph = Graph(maxIterations: 2, nodes: ["a", "b"]).AddNode("a", Step("a")).AddNode("b", Step("b")).AddEdge("a", "b");

        var result = await graph.RunAsync("a", Zero, []);

        Assert.That(result.Reason, Is.EqualTo(GraphRunReason.Completed));
        Assert.That(result.IterationsExecuted, Is.EqualTo(2));
    }

    /// <summary>
    /// <c>maxIterations</c> is documented as a "hard upper bound on node transitions". Fan-out branches count as
    /// iterations, so a run must not execute more of them than the bound.
    /// </summary>
    [Test]
    public async Task MaxIterations_IsNotExceededByAFanOut()
    {
        var graph = Graph(maxIterations: 2, nodes: ["a", "b", "c", "d"])
            .AddNode("a", Step("a")).AddNode("b", Step("b")).AddNode("c", Step("c")).AddNode("d", Step("d"))
            .AddFanOutEdge("a", "b", "c", "d");

        var result = await graph.RunAsync("a", Zero, []);

        TestContext.Out.WriteLine($"reason={result.Reason} iterations={result.IterationsExecuted} log={result.FinalState.Log}");
        Assert.That(result.IterationsExecuted, Is.LessThanOrEqualTo(2), "More node executions than maxIterations allows.");
    }

    // ================================================================ fan-out and Send

    [Test]
    public async Task FanOut_BranchesRunConcurrently_GetTheSameInputState_AndMergeInDeclarationOrder()
    {
        var inputs = new ConcurrentBag<int>();
        var gate = new TaskCompletionSource();
        var arrived = 0;
        GraphNodeDelegate<S> Branch(string name, int delay) => async (s, _, ct) =>
        {
            inputs.Add(s.Count);
            if (Interlocked.Increment(ref arrived) == 2) gate.SetResult();
            await gate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await Task.Delay(delay, ct);
            return new S(0, name);
        };
        // Nodes return deltas; the merge adds them up.
        var graph = new AgentGraph<S>(Factory(), [Def("root"), Def("slow"), Def("fast")], (acc, d) => new S(acc.Count + d.Count, acc.Log + d.Log))
            .AddNode("root", (_, _, _) => ValueTask.FromResult(new S(1, "R")))
            .AddNode("slow", Branch("S", 100))
            .AddNode("fast", Branch("F", 0))
            .AddFanOutEdge("root", "slow", "fast");

        var result = await graph.RunAsync("root", Zero, []);

        Assert.That(inputs, Is.EquivalentTo(new[] { 1, 1 }), "Both branches should get the state after the root node.");
        Assert.That(result.FinalState.Log, Is.EqualTo("RSF"), "Branches should merge in declaration order, not finish order.");
        Assert.That(result.IterationsExecuted, Is.EqualTo(3));
    }

    [Test]
    public async Task FanOut_ABranchFailure_FailsTheRun()
    {
        var graph = Graph(nodes: ["a", "b", "c"])
            .AddNode("a", Step("a")).AddNode("b", Step("b")).AddNode("c", (_, _, _) => throw new TimeoutException("branch c"))
            .AddFanOutEdge("a", "b", "c");

        await Assert.ThatAsync(async () => await graph.RunAsync("a", Zero, []), Throws.InstanceOf<TimeoutException>());
    }

    [Test]
    public async Task Send_EachPacketRunsWithItsOwnState_AndAnEmptyListRunsNothing()
    {
        var graph = new AgentGraph<S>(Factory(), [Def("split"), Def("work")], (acc, b) => acc with { Count = acc.Count + b.Count })
            .AddNode("split", (s, _, _) => ValueTask.FromResult(s))
            .AddNode("work", (s, _, _) => ValueTask.FromResult(s with { Count = s.Count * 10 }))
            .AddSendEdge("split", s => s.Count == 0 ? [] : [new SendPacket<S>("work", new S(1, "")), new SendPacket<S>("work", new S(2, ""))]);

        var withPackets = await graph.RunAsync("split", new S(5, ""), []);
        var empty = await graph.RunAsync("split", Zero, []);

        Assert.That(withPackets.FinalState.Count, Is.EqualTo(5 + 5 + 10 + 20));
        Assert.That(withPackets.IterationsExecuted, Is.EqualTo(3));
        Assert.That(empty.IterationsExecuted, Is.EqualTo(1));
    }

    [Test]
    public async Task Send_ToAnUnregisteredNode_FailsBeforeAnyBranchRuns()
    {
        var ran = 0;
        var graph = Graph(nodes: ["split", "work"])
            .AddNode("split", Step("s"))
            .AddNode("work", (s, _, _) => { Interlocked.Increment(ref ran); return ValueTask.FromResult(s); })
            .AddSendEdge("split", _ => [new SendPacket<S>("work", Zero), new SendPacket<S>("ghost", Zero)]);

        await Assert.ThatAsync(async () => await graph.RunAsync("split", Zero, []), Throws.InvalidOperationException.With.Message.Contains("ghost"));
        Assert.That(ran, Is.Zero);
    }

    // ================================================================ subgraphs

    [Test]
    public async Task Subgraph_MapsStateInAndOut_AndRunsWithoutAnAgentDefinition()
    {
        var inner = new AgentGraph<int>(Factory(), [Def("double")], (_, b) => b)
            .AddNode("double", (n, _, _) => ValueTask.FromResult(n * 2));
        var outer = Graph(nodes: ["pre"])
            .AddNode("pre", Step("p"))
            .AddSubgraph("sub", inner, "double", s => s.Count, (s, n) => s with { Count = n, Log = s.Log + "|sub" })
            .AddEdge("pre", "sub");

        var result = await outer.RunAsync("pre", new S(4, ""), []);

        Assert.That(result.FinalState, Is.EqualTo(new S(10, "p|sub")));
    }

    [Test]
    public async Task Subgraph_InnerFailure_PropagatesToTheOuterRun()
    {
        var inner = new AgentGraph<int>(Factory(), [Def("boom")], (_, b) => b)
            .AddNode("boom", (_, _, _) => throw new InvalidOperationException("inner"));
        var outer = Graph().AddSubgraph("sub", inner, "boom", s => s.Count, (s, _) => s);

        await Assert.ThatAsync(async () => await outer.RunAsync("sub", Zero, []), Throws.InvalidOperationException.With.Message.EqualTo("inner"));
    }

    // ================================================================ streaming

    [Test]
    public async Task Streaming_YieldsOneEventPerNodeThenAFinalEndEvent()
    {
        GraphNodeDelegate<S> Delta(string name) => (_, _, _) => ValueTask.FromResult(new S(1, name));
        var graph = new AgentGraph<S>(Factory(), new[] { "a", "b", "c", "d" }.Select(Def), (acc, d) => new S(acc.Count + d.Count, acc.Log + d.Log))
            .AddNode("a", Delta("a")).AddNode("b", Delta("b")).AddNode("c", Delta("c")).AddNode("d", Delta("d"))
            .AddFanOutEdge("a", "b", "c").AddEdge("a", "d");
        var events = new List<GraphStreamEvent<S>>();

        await foreach (var e in graph.RunStreamingAsync("a", Zero, []))
            events.Add(e);

        Assert.That(events.Select(e => e.NodeName), Is.EqualTo(new[] { "a", "b", "c", "d", AgentGraph<S>.End }));
        Assert.That(events.Take(4).Select(e => e.IsFinal), Is.All.False);
        Assert.That(events[^1].IsFinal, Is.True);
        Assert.That(events[^1].Reason, Is.EqualTo(GraphRunReason.Completed));
        Assert.That(events[^1].StateAfterNode.Log, Is.EqualTo("abcd"));
    }

    [Test]
    public async Task Streaming_MaxIterations_EndsWithAFinalEventCarryingTheReason()
    {
        var graph = Graph(maxIterations: 3, nodes: ["a"]).AddNode("a", Step("a")).AddConditionalEdge("a", _ => "a");
        var events = new List<GraphStreamEvent<S>>();

        await foreach (var e in graph.RunStreamingAsync("a", Zero, []))
            events.Add(e);

        Assert.That(events, Has.Count.EqualTo(4));
        Assert.That(events[^1].IsFinal, Is.True);
        Assert.That(events[^1].Reason, Is.EqualTo(GraphRunReason.MaxIterationsReached));
        Assert.That(events[^1].StateAfterNode.Count, Is.EqualTo(3));
    }

    /// <summary>
    /// RunStreamingAsync documents: "The final event always has IsFinal = true and NodeName = End". That should
    /// hold when the run stops at the iteration limit too. Regression coverage for #145.
    /// </summary>
    [Test]
    public async Task Streaming_FinalEventIsAlwaysNamedEnd()
    {
        var graph = Graph(maxIterations: 2, nodes: ["a"]).AddNode("a", Step("a")).AddConditionalEdge("a", _ => "a");
        GraphStreamEvent<S>? last = null;

        await foreach (var e in graph.RunStreamingAsync("a", Zero, []))
            last = e;

        Assert.That(last!.NodeName, Is.EqualTo(AgentGraph<S>.End));
    }

    [Test]
    public async Task Streaming_ValidationErrors_AreRaised()
    {
        var graph = Graph(nodes: ["a"]).AddNode("a", Step("a")).AddEdge("a", "ghost");

        await Assert.ThatAsync(async () => { await foreach (var _ in graph.RunStreamingAsync("a", Zero, [])) { } }, Throws.InvalidOperationException);
    }

    // ================================================================ history and resume

    [Test]
    public async Task History_RecordsOneChainedSnapshotPerNode()
    {
        var history = new InMemoryGraphHistoryStore();
        var graph = Graph(history: history, nodes: ["a", "b"]).AddNode("a", Step("a")).AddNode("b", Step("b")).AddEdge("a", "b");

        await graph.RunAsync("a", Zero, [], graphSessionId: "hist-1");
        var snaps = await history.ListSnapshotsAsync("hist-1");

        Assert.That(snaps.Select(s => s.NodeName), Is.EqualTo(new[] { "a", "b" }));
        Assert.That(snaps.Select(s => s.StateVersion), Is.EqualTo(new[] { 1, 2 }));
        Assert.That(snaps[0].ParentSnapshotId, Is.Null);
        Assert.That(snaps[1].ParentSnapshotId, Is.EqualTo(snaps[0].SnapshotId));
    }

    [Test]
    public async Task Resume_FromASnapshot_StartsABranchWithTheSavedState()
    {
        var history = new InMemoryGraphHistoryStore();
        var graph = Graph(history: history, nodes: ["a", "b"]).AddNode("a", Step("a")).AddNode("b", Step("b")).AddEdge("a", "b");
        await graph.RunAsync("a", Zero, [], graphSessionId: "orig");
        var first = (await history.ListSnapshotsAsync("orig"))[0];

        var branch = await graph.ResumeFromSnapshotAsync(first.SnapshotId, "b", newSessionId: "branch-1");
        var branchSnaps = await history.ListSnapshotsAsync("branch-1");

        Assert.That(branch.FinalState, Is.EqualTo(new S(2, "ab")));
        Assert.That(branchSnaps.Single().BranchedFromSessionId, Is.EqualTo("orig"));
        Assert.That(branchSnaps.Single().ReplayedFromSnapshotId, Is.EqualTo(first.SnapshotId));
    }

    [Test]
    public async Task Resume_WithoutAStore_OrAnUnknownSnapshot_Fails()
    {
        var noStore = Graph(nodes: ["a"]).AddNode("a", Step("a"));
        var withStore = Graph(history: new InMemoryGraphHistoryStore(), nodes: ["a"]).AddNode("a", Step("a"));

        await Assert.ThatAsync(async () => await noStore.ResumeFromSnapshotAsync("snap-x", "a"), Throws.InvalidOperationException);
        await Assert.ThatAsync(async () => await withStore.ResumeFromSnapshotAsync("snap-x", "a"), Throws.InstanceOf<KeyNotFoundException>());
        await Assert.ThatAsync(async () => await withStore.ResumeFromSnapshotAsync(" ", "a"), Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public async Task HistoryStore_EvictsTheOldestSnapshotsPastTheLimit()
    {
        var history = new InMemoryGraphHistoryStore(maxSnapshotsPerSession: 2);
        var graph = Graph(history: history, nodes: ["a"]).AddNode("a", Step("a")).AddConditionalEdge("a", s => s.Count < 4 ? "a" : AgentGraph<S>.End);

        await graph.RunAsync("a", Zero, [], graphSessionId: "evict");
        var snaps = await history.ListSnapshotsAsync("evict");

        Assert.That(snaps.Select(s => s.StateVersion), Is.EqualTo(new[] { 3, 4 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new InMemoryGraphHistoryStore(0));
    }

    // ================================================================ diagrams

    [Test]
    public void Mermaid_ShowsNodesEdgesFanOutSendAndSubgraphs()
    {
        var inner = new AgentGraph<int>(Factory(), [], (_, b) => b).AddNode("x", (n, _, _) => ValueTask.FromResult(n));
        var graph = Graph(nodes: ["plan step", "b", "c"])
            .AddNode("plan step", Step("a")).AddNode("b", Step("b")).AddNode("c", Step("c"))
            .AddSubgraph("sub", inner, "x", _ => 0, (s, _) => s)
            .AddEdge("plan step", "b").AddConditionalEdge("b", _ => AgentGraph<S>.End)
            .AddFanOutEdge("plan step", "b", "c").AddSendEdge("c", _ => []);

        var mermaid = graph.ToMermaid("LR");

        Assert.That(mermaid, Does.StartWith("graph LR"));
        Assert.That(mermaid, Does.Contain("plan_step[\"plan step\"]"));
        Assert.That(mermaid, Does.Contain("sub[[\"sub\"]]"));
        Assert.That(mermaid, Does.Contain("plan_step --> b"));
        Assert.That(mermaid, Does.Contain("plan_step ==>|fan-out| c"));
        Assert.That(mermaid, Does.Contain("b -.->|condition|"));
        Assert.That(mermaid, Does.Contain("c -.->|send|"));
    }

    [Test]
    public void Dot_RendersTheEndSentinelAsEnd()
    {
        var graph = Graph(nodes: ["a"]).AddNode("a", Step("a")).AddEdge("a", AgentGraph<S>.End);

        var dot = graph.ToDot("G");

        Assert.That(dot, Does.StartWith("digraph G {"));
        Assert.That(dot, Does.Contain("\"a\" -> \"END\";"));
        Assert.That(dot, Does.Not.Contain("__END__"));
        Assert.That(dot.TrimEnd(), Does.EndWith("}"));
    }

    // ================================================================ termination conditions

    private static AgentTurnResult Turn(string text = "ok", int? prompt = null, int? completion = null) =>
        new([new AgentMessage("assistant", text)], new AgentTurnTelemetry(TimeSpan.Zero, PromptTokens: prompt, CompletionTokens: completion));

    [TestCase(0)]
    [TestCase(-1)]
    public void Conditions_NonPositiveLimits_AreRejected(int limit)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new MaxTurnsTermination(limit));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new TokenBudgetTermination(limit));
    }

    [TestCase("")]
    [TestCase("  ")]
    public void TextMention_BlankPhrase_IsRejected(string phrase) =>
        Assert.Throws(Is.InstanceOf<ArgumentException>(), () => _ = new TextMentionTermination(phrase));

    [Test]
    public void MaxTurns_IsInclusiveAndStaysTriggeredAfterTheLimit()
    {
        var condition = new MaxTurnsTermination(1);

        Assert.That(condition.ShouldTerminate(Turn(), 0), Is.False);
        Assert.That(condition.ShouldTerminate(Turn(), 1), Is.True);
        Assert.That(condition.ShouldTerminate(Turn(), 7), Is.True);
    }

    [Test]
    public void TextMention_HonoursAnOrdinalComparison_AndChecksEveryOutputMessage()
    {
        var exact = new TextMentionTermination("DONE", StringComparison.Ordinal);
        var twoMessages = new AgentTurnResult([new AgentMessage("assistant", "first"), new AgentMessage("assistant", "now DONE")], new AgentTurnTelemetry(TimeSpan.Zero));

        Assert.That(exact.ShouldTerminate(Turn("done"), 1), Is.False);
        Assert.That(exact.ShouldTerminate(twoMessages, 1), Is.True);
        Assert.That(exact.ShouldTerminate(new AgentTurnResult([], new AgentTurnTelemetry(TimeSpan.Zero)), 1), Is.False);
    }

    [Test]
    public void TokenBudget_TurnsWithoutTokenData_AreNotCounted()
    {
        var condition = new TokenBudgetTermination(10);

        for (var i = 0; i < 5; i++)
            Assert.That(condition.ShouldTerminate(Turn(), i + 1), Is.False);

        Assert.That(condition.ShouldTerminate(Turn(prompt: 6, completion: 4), 6), Is.True);
    }

    /// <summary>The class summary says it terminates when usage "exceeds" the budget. Records the boundary.</summary>
    [Test]
    public void TokenBudget_ExactlyAtTheBudget_Boundary()
    {
        var condition = new TokenBudgetTermination(100);

        var atBudget = condition.ShouldTerminate(Turn(prompt: 60, completion: 40), 1);

        TestContext.Out.WriteLine($"Terminates at exactly the budget: {atBudget}");
        Assert.That(atBudget, Is.True, "Observed behaviour: the budget is inclusive.");
    }

    [Test]
    public void Any_TriggersOnTheFirstMatchingCondition_AndAll_NeedsEveryCondition()
    {
        var any = ITerminationCondition.Any(new TextMentionTermination("STOP"), new MaxTurnsTermination(3));
        var all = ITerminationCondition.All(new TextMentionTermination("STOP"), new MaxTurnsTermination(3));

        Assert.That(any.ShouldTerminate(Turn("STOP"), 1), Is.True);
        Assert.That(any.ShouldTerminate(Turn("go"), 3), Is.True);
        Assert.That(any.ShouldTerminate(Turn("go"), 1), Is.False);
        Assert.That(all.ShouldTerminate(Turn("STOP"), 1), Is.False);
        Assert.That(all.ShouldTerminate(Turn("STOP"), 3), Is.True);
    }

    [Test]
    public void Composites_ResetEveryInnerCondition()
    {
        var budget = new TokenBudgetTermination(100);
        var any = ITerminationCondition.Any(new MaxTurnsTermination(99), budget);
        any.ShouldTerminate(Turn(prompt: 90), 1);

        any.Reset();

        Assert.That(budget.ShouldTerminate(Turn(prompt: 20), 1), Is.False, "Reset did not reach the inner budget.");
    }

    [Test]
    public void Composites_CanBeNested()
    {
        var nested = ITerminationCondition.Any(
            ITerminationCondition.All(new TextMentionTermination("A"), new TextMentionTermination("B")),
            new MaxTurnsTermination(10));

        Assert.That(nested.ShouldTerminate(Turn("A only"), 1), Is.False);
        Assert.That(nested.ShouldTerminate(Turn("A and B"), 1), Is.True);
        Assert.That(nested.ShouldTerminate(Turn("x"), 10), Is.True);
    }

    /// <summary>Records the empty composites: All() of nothing is vacuously true, Any() of nothing never fires.</summary>
    [Test]
    public void Composites_WithNoConditions()
    {
        Assert.That(ITerminationCondition.All().ShouldTerminate(Turn(), 1), Is.True);
        Assert.That(ITerminationCondition.Any().ShouldTerminate(Turn(), 1), Is.False);
    }

    /// <summary>
    /// All(...) stops evaluating at the first condition that is false. A stateful condition after it (here the
    /// token budget) then never sees that turn, so its running total is wrong. Over two turns of 60 tokens the
    /// budget of 100 is used up and the phrase appears, so All should fire on the second turn.
    /// </summary>
    [Test]
    public void All_StillFeedsEveryTurnToStatefulConditions()
    {
        var all = ITerminationCondition.All(new TextMentionTermination("DONE"), new TokenBudgetTermination(100));

        var first = all.ShouldTerminate(Turn("working", prompt: 60), 1);
        var second = all.ShouldTerminate(Turn("DONE", prompt: 60), 2);

        Assert.That(first, Is.False);
        Assert.That(second, Is.True, "120 of 100 tokens were used and DONE was said, but All did not fire.");
    }
}
