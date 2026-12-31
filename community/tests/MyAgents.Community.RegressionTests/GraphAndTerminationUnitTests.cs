using Microsoft.Extensions.DependencyInjection;
using MyAgents.Core;
using MyAgents.Core.Workflows;

namespace MyAgents.Tests;

/// <summary>Agent graphs (routing, iteration limits, agent nodes) and termination conditions.</summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class GraphAndTerminationUnitTests
{
    public sealed record Counter(int Count, string Text);

    private static AgentTurnResult TurnWithTokens(int prompt, int completion, string text = "ok") =>
        new([new AgentMessage("assistant", text)], new AgentTurnTelemetry(TimeSpan.Zero, PromptTokens: prompt, CompletionTokens: completion));

    [Test]
    public async Task Graph_LoopsThroughAConditionalEdgeUntilItCompletes()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var factory = AgentTestKit.CreateSessionFactory(new ScriptedChatClient(_ => "unused"), new ServiceCollection().BuildServiceProvider());
        // Every node needs a registered agent definition, even a node that never calls its agent.
        var tick = new AgentDefinition("tick", [], "Counter node.", []);
        var graph = new AgentGraph<Counter>(factory, [tick], (_, next) => next, maxIterations: 20)
            .AddNode("tick", (state, session, token) => ValueTask.FromResult(state with { Count = state.Count + 1 }))
            .AddConditionalEdge("tick", state => state.Count < 3 ? "tick" : AgentGraph<Counter>.End);

        var result = await graph.RunAsync("tick", new Counter(0, ""), AgentTestKit.UserMessage("start"), null, ct);

        Assert.That(result.Reason, Is.EqualTo(GraphRunReason.Completed));
        Assert.That(result.FinalState.Count, Is.EqualTo(3), "The loop did not run until its condition was met.");
    }

    [Test]
    public async Task Graph_StopsAtTheIterationLimitWhenTheLoopNeverEnds()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var factory = AgentTestKit.CreateSessionFactory(new ScriptedChatClient(_ => "unused"), new ServiceCollection().BuildServiceProvider());
        var tick = new AgentDefinition("tick", [], "Counter node.", []);
        var graph = new AgentGraph<Counter>(factory, [tick], (_, next) => next, maxIterations: 5)
            .AddNode("tick", (state, session, token) => ValueTask.FromResult(state with { Count = state.Count + 1 }))
            .AddConditionalEdge("tick", _ => "tick");

        var result = await graph.RunAsync("tick", new Counter(0, ""), AgentTestKit.UserMessage("start"), null, ct);

        Assert.That(result.Reason, Is.EqualTo(GraphRunReason.MaxIterationsReached));
        Assert.That(result.IterationsExecuted, Is.EqualTo(5));
        Assert.That(result.FinalState.Count, Is.EqualTo(5));
    }

    [Test]
    public async Task Graph_AgentNodeRunsItsAgentAndStoresTheReply()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => "Draft from the writer.");
        var factory = AgentTestKit.CreateSessionFactory(chat, new ServiceCollection().BuildServiceProvider());
        var writer = new AgentDefinition("writer", [], "Writes a draft.", []);
        var graph = new AgentGraph<Counter>(factory, [writer], (_, next) => next)
            .AddNode("writer", async (state, session, token) =>
            {
                var turn = await session.InvokeAsync(AgentTestKit.UserMessage("Write the draft."), token);
                return state with { Text = AgentTestKit.AssistantText(turn) };
            })
            .AddEdge("writer", AgentGraph<Counter>.End);

        var result = await graph.RunAsync("writer", new Counter(0, ""), AgentTestKit.UserMessage("start"), null, ct);

        Assert.That(result.Reason, Is.EqualTo(GraphRunReason.Completed));
        Assert.That(result.FinalState.Text, Is.EqualTo("Draft from the writer."));
        Assert.That(chat.Calls, Is.EqualTo(1), "The agent node did not call its model exactly once.");
    }

    [Test]
    public void MaxTurns_TerminatesOnceTheLimitIsReached()
    {
        var condition = new MaxTurnsTermination(2);
        var turn = TurnWithTokens(1, 1);

        Assert.That(condition.ShouldTerminate(turn, 1), Is.False);
        Assert.That(condition.ShouldTerminate(turn, 2), Is.True);
    }

    [Test]
    public void TextMention_MatchesCaseInsensitivelyAndOnlyWhenPresent()
    {
        var condition = new TextMentionTermination("DONE");

        Assert.That(condition.ShouldTerminate(TurnWithTokens(1, 1, "All done."), 1), Is.True);
        Assert.That(condition.ShouldTerminate(TurnWithTokens(1, 1, "Still pending."), 1), Is.False);
    }

    [Test]
    public void TokenBudget_AccumulatesAcrossTurnsAndResets()
    {
        var condition = new TokenBudgetTermination(100);

        Assert.That(condition.ShouldTerminate(TurnWithTokens(40, 20), 1), Is.False, "60 of 100 tokens used.");
        Assert.That(condition.ShouldTerminate(TurnWithTokens(30, 20), 2), Is.True, "110 tokens used, over the budget.");

        condition.Reset();
        Assert.That(condition.ShouldTerminate(TurnWithTokens(40, 20), 1), Is.False, "Reset did not clear the consumed tokens.");
    }
}
