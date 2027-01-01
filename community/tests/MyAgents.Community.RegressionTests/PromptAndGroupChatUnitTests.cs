using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Prompts;

namespace MyAgents.Tests;

/// <summary>Prompt registry templates reaching the model, and a round-robin group chat with termination.</summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class PromptAndGroupChatUnitTests
{
    [Test]
    public async Task PromptRegistry_PinnedVersionIsRenderedWithItsVariablesIntoTheSystemPrompt()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var registry = new PromptRegistry()
            .Register(new PromptTemplateDefinition("assistant", "1.0", "You are {product} v1."))
            .Register(new PromptTemplateDefinition("assistant", "2.0", "You are {product} v2. Be brief."));

        string? systemPrompt = null;
        var chat = ScriptedChatClient.FromMessages(messages =>
        {
            systemPrompt = messages.Select(m => m.Text).FirstOrDefault(t => t.Contains("You are ", StringComparison.Ordinal));
            return "ok";
        });
        var variables = new Dictionary<string, string> { ["product"] = "MyAgents" };
        var session = AgentTestKit.CreateSession(
            chat,
            "prompt-registry-1",
            [new PromptRegistryFeature(registry, "assistant", "1.0", variables)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("Hello."), ct);

        TestContext.Out.WriteLine($"System prompt sent: {systemPrompt}");
        Assert.That(systemPrompt, Is.Not.Null, "The rendered template never reached the model.");
        Assert.That(systemPrompt, Does.Contain("You are MyAgents v1."), "The pinned version or its variables were not applied.");
        Assert.That(systemPrompt, Does.Not.Contain("v2"), "The session used a different template version than the one pinned.");
        Assert.That(systemPrompt, Does.Not.Contain("{product}"), "A template variable was left unrendered.");
    }

    [Test]
    public async Task GroupChat_AlternatesAgentsUntilMaxTurns()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = ScriptedChatClient.FromMessages(messages =>
            messages.Any(m => m.Text.Contains("You are the critic", StringComparison.Ordinal))
                ? "APPROVED"
                : "Here is a draft.");
        var writer = new AgentDefinition("writer", [new SystemPromptFeature("You are the writer.")], "Writes.", []);
        var critic = new AgentDefinition("critic", [new SystemPromptFeature("You are the critic.")], "Critiques.", []);
        var chatRoom = new GroupChat(
            new GroupChatOptions([writer, critic], MaxTurns: 4),
            AgentTestKit.CreateSessionFactory(chat, new ServiceCollection().BuildServiceProvider()));

        var result = await chatRoom.RunAsync(AgentTestKit.UserMessage("Write a short note."), null, ct);

        Assert.That(result.TotalTurns, Is.EqualTo(4));
        Assert.That(chat.Calls, Is.EqualTo(4), "Each turn should call the model once.");
        Assert.That(result.LastSpeaker, Is.EqualTo("critic"), "The last turn should belong to the second agent.");
    }

    [Test]
    public async Task GroupChat_StopsEarlyWhenTheTerminationConditionIsMet()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = ScriptedChatClient.FromMessages(messages =>
            messages.Any(m => m.Text.Contains("You are the critic", StringComparison.Ordinal))
                ? "APPROVED"
                : "Here is a draft.");
        var writer = new AgentDefinition("writer", [new SystemPromptFeature("You are the writer.")], "Writes.", []);
        var critic = new AgentDefinition("critic", [new SystemPromptFeature("You are the critic.")], "Critiques.", []);
        var chatRoom = new GroupChat(
            new GroupChatOptions([writer, critic], MaxTurns: 6, Termination: new TextMentionTermination("APPROVED")),
            AgentTestKit.CreateSessionFactory(chat, new ServiceCollection().BuildServiceProvider()));

        var result = await chatRoom.RunAsync(AgentTestKit.UserMessage("Write a short note."), null, ct);

        Assert.That(result.TotalTurns, Is.EqualTo(2), "The chat did not stop when the critic approved.");
        Assert.That(result.LastSpeaker, Is.EqualTo("critic"));
        Assert.That(result.Conversation.Last().Content, Is.EqualTo("APPROVED"));
    }
}
