using System.Text.Json;
using Microsoft.Extensions.AI;
using MyAgents.Agents;
using MyAgents.Core;

namespace MyAgents.Tests;

/// <summary>Tool calls made during a streamed turn on the local lfm3:1.7b model.</summary>
[TestFixture]
[Category("Integration")]
[Category("LiveModel")]
[CancelAfter(180_000)]
public sealed class StreamingToolCallIntegrationTests
{
    private const string WeatherTool = "get_weather";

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
    public async Task Stream_ToolIsCalledAndItsResultReachesTheStreamedReply()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var calledWith = new List<string>();
        var tools = new ToolsFeature();
        Func<string, string> weather = city =>
        {
            calledWith.Add(city);
            return $"Sunny and 22 C in {city}.";
        };
        tools.AddFunction(weather, WeatherTool, "Gets the current weather for a city.", JsonSerializerOptions.Default);
        var observer = new RecordingToolObserver();
        var session = AgentTestKit.CreateSession(
            _chat,
            "stream-tool-1",
            [tools, new ToolObserverFeature([observer])]);

        var chunks = new List<AgentTurnResult>();
        await foreach (var chunk in session.InvokeStreamingAsync(
            AgentTestKit.UserMessage("What is the weather in Paris? Use the get_weather tool."),
            ct))
        {
            chunks.Add(chunk);
        }

        var reply = string.Concat(
            chunks.SelectMany(c => c.Output).Where(m => m.Role == "assistant").Select(m => m.Content));
        TestContext.Out.WriteLine($"Chunks: {chunks.Count}; Tool calls: {string.Join(", ", observer.CalledTools)}");
        TestContext.Out.WriteLine($"Streamed reply: {reply}");

        Assert.That(chunks, Is.Not.Empty, "The stream produced no chunks.");
        Assert.That(observer.CalledTools, Does.Contain(WeatherTool), "The streamed turn never called the tool.");
        Assert.That(calledWith.Any(c => c.Contains("Paris", StringComparison.OrdinalIgnoreCase)), Is.True,
            "The tool was not called with Paris.");
        Assert.That(reply, Does.Contain("Sunny").IgnoreCase, "The tool result did not reach the streamed reply.");
    }
}
