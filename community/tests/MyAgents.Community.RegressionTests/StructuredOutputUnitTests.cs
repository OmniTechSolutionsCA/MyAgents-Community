using System.Text.Json;
using MyAgents.Agents;
using MyAgents.Core;

namespace MyAgents.Tests;

/// <summary>Structured output validation and retry, driven through a real turn with a scripted model.</summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class StructuredOutputUnitTests
{
    public sealed record CityWeather(string City, int Temperature);

    [Test]
    public async Task StructuredOutput_RetriesWithACorrectionWhenTheReplyIsNotJson()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var replies = new Queue<string>(new[]
        {
            "Sure, here it is.",
            "{\"City\":\"Paris\",\"Temperature\":22}",
        });
        var chat = new ScriptedChatClient(_ => replies.Dequeue());
        var session = AgentTestKit.CreateSession(
            chat,
            "structured-retry-1",
            [new StructuredOutputFeature<CityWeather>()]);

        var result = await session.InvokeAsync(
            AgentTestKit.UserMessage("Give me the weather for Paris as JSON."),
            ct);

        var weather = JsonSerializer.Deserialize<CityWeather>(AgentTestKit.AssistantText(result));
        Assert.That(weather, Is.EqualTo(new CityWeather("Paris", 22)));
        Assert.That(chat.Calls, Is.EqualTo(2), "The invalid reply was not retried.");
        Assert.That(chat.UserPrompts[1], Does.Contain("The JSON output was invalid"),
            "The retry did not tell the model what was wrong.");
    }

    [Test]
    public async Task StructuredOutput_FailsAfterTheRetryLimit()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var chat = new ScriptedChatClient(_ => "Not JSON at all.");
        var session = AgentTestKit.CreateSession(
            chat,
            "structured-limit-1",
            [new StructuredOutputFeature<CityWeather>(maxValidationRetries: 1)]);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.InvokeAsync(AgentTestKit.UserMessage("Give me the weather for Paris as JSON."), ct).AsTask());

        Assert.That(error!.Message, Does.Contain("valid JSON"));
        Assert.That(chat.Calls, Is.EqualTo(2), "Expected one attempt plus one retry.");
    }
}
