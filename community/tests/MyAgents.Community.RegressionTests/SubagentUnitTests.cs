using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Core;

namespace MyAgents.Tests;

/// <summary>Subagent dispatcher behaviour, called directly with a scripted model.</summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class SubagentUnitTests
{
    private static AgentDefinition Researcher() => new("researcher", [], "Researches a topic.", []);

    private static HierarchicalSubagentDispatcher CreateDispatcher(IChatClient chat, params AgentDefinition[] subagents) =>
        new(AgentTestKit.CreateSessionFactory(chat, new ServiceCollection().BuildServiceProvider()), subagents);

    [Test]
    public async Task Delegate_ReturnsTheSubagentOutputAsCompleted()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => "Child result: 42");
        using var dispatcher = CreateDispatcher(chat, Researcher());

        var result = await dispatcher.DelegateAsync(new SubagentTask("task-1", "researcher", "Find the answer."), ct);

        Assert.That(result.Status, Is.EqualTo(SubagentExecutionState.Completed), result.ErrorMessage);
        Assert.That(result.FinalOutput, Is.EqualTo("Child result: 42"));
        Assert.That(chat.UserPrompts.Any(p => p.Contains("Find the answer.", StringComparison.Ordinal)), Is.True,
            "The subagent did not receive its instructions.");
    }

    [Test]
    public async Task Delegate_AllowsDepthUpToTheLimitAndRejectsBeyondIt()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => "Child result.");
        using var dispatcher = CreateDispatcher(chat, Researcher());

        // The default MaxDelegationDepth is 3.
        var atLimit = await dispatcher.DelegateAsync(
            new SubagentTask("depth-3", "researcher", "At the limit.", CurrentDepth: 3), ct);
        Assert.That(atLimit.Status, Is.EqualTo(SubagentExecutionState.Completed));

        await Assert.ThrowsAsync<MaxDelegationDepthExceededException>(() =>
            dispatcher.DelegateAsync(new SubagentTask("depth-4", "researcher", "Too deep.", CurrentDepth: 4), ct).AsTask());

        Assert.That(chat.Calls, Is.EqualTo(1), "The rejected task still reached the model.");
    }

    [Test]
    public async Task Delegate_UnknownSubagentIsRejectedBeforeAnyModelCall()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => "Unused.");
        using var dispatcher = CreateDispatcher(chat, Researcher());

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            dispatcher.DelegateAsync(new SubagentTask("task-x", "writer", "Write something."), ct).AsTask());

        Assert.That(chat.Calls, Is.Zero);
        Assert.That(dispatcher.GetAvailableSubagentNames(), Is.EqualTo(new[] { "researcher" }));
    }

    [Test]
    public async Task Fork_RunsInTheBackgroundAndItsResultCanBePolled()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => "Background done.");
        using var dispatcher = CreateDispatcher(chat, Researcher());

        var handle = await dispatcher.ForkAsync(new SubagentTask("fork-1", "researcher", "Background work."), ct);
        Assert.That(handle.TaskId, Is.EqualTo("fork-1"));

        SubagentResult? result = null;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            result = await dispatcher.GetTaskResultAsync("fork-1", ct);
            if (result is not null &&
                result.Status is SubagentExecutionState.Completed or SubagentExecutionState.Failed or SubagentExecutionState.Canceled)
            {
                break;
            }

            await Task.Delay(50, ct);
        }

        Assert.That(result, Is.Not.Null, "The background task was never found.");
        Assert.That(result!.Status, Is.EqualTo(SubagentExecutionState.Completed), result.ErrorMessage);
        Assert.That(result.FinalOutput, Is.EqualTo("Background done."));
        Assert.That(await dispatcher.GetTaskResultAsync("no-such-task", ct), Is.Null);
    }
}
