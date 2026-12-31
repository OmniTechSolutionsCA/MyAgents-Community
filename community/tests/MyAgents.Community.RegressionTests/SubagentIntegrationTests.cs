using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Core;

namespace MyAgents.Tests;

/// <summary>A parent agent, running on the local lfm3:1.7b model, delegates work to a subagent.</summary>
[TestFixture]
[Category("Integration")]
[Category("LiveModel")]
[CancelAfter(180_000)]
public sealed class SubagentIntegrationTests
{
    /// <summary>Forwards to the real model and records each prompt and reply, so the subagent's calls can be inspected.</summary>
    private sealed class RecordingChatClient(IChatClient inner) : IChatClient
    {
        public List<(string Prompt, string Reply)> Exchanges { get; } = [];

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var prompt = messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
            var response = await inner.GetResponseAsync(messages, options, cancellationToken);
            Exchanges.Add((prompt, response.Text));
            return response;
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            inner.GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            inner.GetService(serviceType, serviceKey);

        public void Dispose()
        {
            // The fixture owns the inner client and disposes it.
        }
    }

    private IChatClient _chat = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _chat = AgentTestKit.CreateChatClient();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        (_chat as IDisposable)?.Dispose();
    }

    [Test]
    public async Task Parent_DelegatesToSubagentAndUsesItsOutput()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var subagent = new AgentDefinition(
            "researcher",
            [new SystemPromptFeature("Answer in one short sentence.")],
            "Researches a topic.",
            []);
        var childModel = new RecordingChatClient(_chat);
        using var dispatcher = new HierarchicalSubagentDispatcher(
            AgentTestKit.CreateSessionFactory(childModel, new ServiceCollection().BuildServiceProvider()),
            [subagent]);
        var observer = new RecordingToolObserver();
        var parent = AgentTestKit.CreateSession(
            _chat,
            "parent-delegate-1",
            [new SubagentDelegationFeature(dispatcher), new ToolObserverFeature([observer])]);

        var result = await parent.InvokeAsync(
            AgentTestKit.UserMessage(
                "Use the delegate_to_subagent tool with target_agent set to \"researcher\" and instructions set to " +
                "\"Name one fact about the Moon.\". Then reply with the researcher's answer."),
            ct);

        var reply = AgentTestKit.AssistantText(result);
        var childAnswer = childModel.Exchanges.LastOrDefault().Reply ?? string.Empty;
        TestContext.Out.WriteLine($"Tool calls: {string.Join(", ", observer.CalledTools)}");
        TestContext.Out.WriteLine($"Subagent model calls: {childModel.Exchanges.Count}");
        TestContext.Out.WriteLine($"Subagent answer: {childAnswer}");
        TestContext.Out.WriteLine($"Parent reply: {reply}");

        Assert.That(observer.CalledTools, Does.Contain("delegate_to_subagent"), "The model never delegated to the subagent.");

        // The subagent must have called the model with its instructions.
        Assert.That(childModel.Exchanges, Is.Not.Empty, "The subagent never called the model.");
        Assert.That(childModel.Exchanges.Any(e => e.Prompt.Contains("Moon", StringComparison.OrdinalIgnoreCase)), Is.True,
            "The subagent's model call did not include its instructions.");

        // The parent's reply must repeat a distinctive word from the subagent's own answer.
        var distinctiveWords = Regex.Matches(childAnswer, "[A-Za-z]{6,}")
            .Select(m => m.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        Assert.That(distinctiveWords, Is.Not.Empty, "The subagent produced no answer text.");
        Assert.That(distinctiveWords.Any(w => reply.Contains(w, StringComparison.OrdinalIgnoreCase)), Is.True,
            "The parent reply does not repeat any word from the subagent's answer.");
    }
}
