using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyAgents.Core;
using MyAgents.Runtime.Chat;
using OllamaSharp;

namespace MyAgents.Tests;

[TestFixture]
[Category("Integration")]
[Category("LiveModel")]
[CancelAfter(180_000)]
public sealed class OllamaSmokeTests
{
    private const string OllamaEndpoint = "http://localhost:11434";
    private const string ModelId = "lfm3:1.7b";

    private IChatClient _chat = null!;

    private sealed record CityInfo(string City, string Country);

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _chat = new OllamaApiClient(new Uri(OllamaEndpoint), ModelId);
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        (_chat as IDisposable)?.Dispose();
    }

    private static DefaultAgentSessionFactory CreateFactory(IChatClient chat)
    {
        var options = Options.Create(new ChatClientRuntimeOptions
        {
            DefaultModelId = ModelId,
            Temperature = 0.1f,
        });
        var runtime = new ChatClientRuntime(chat, options);
        return new DefaultAgentSessionFactory(
            runtime,
            new ServiceCollection().BuildServiceProvider());
    }

    private static IAgentSession CreateSession(IChatClient chat, string sessionId)
    {
        var definition = new AgentDefinition("smoke", [], "Smoke-test agent", []);
        return CreateFactory(chat).CreateSession(sessionId, definition);
    }

    // ---- Direct Ollama chat client (no MyAgents) ----

    [Test]
    public async Task OllamaChatClient_ReturnsNonEmptyReply()
    {
        var response = await _chat.GetResponseAsync(
            "Reply with the single word: pong",
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Text, Is.Not.Null.And.Not.Empty);
        TestContext.Out.WriteLine($"Raw reply: {response.Text}");
    }

    [Test]
    public async Task OllamaChatClient_StreamingYieldsText()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var text = new StringBuilder();

        await foreach (var update in _chat.GetStreamingResponseAsync(
            "Reply with the single word: pong", cancellationToken: ct))
        {
            text.Append(update.Text);
        }

        Assert.That(text.ToString(), Is.Not.Empty);
        TestContext.Out.WriteLine($"Streamed reply: {text}");
    }

    [Test]
    public async Task OllamaChatClient_RemembersEarlierTurnInHistory()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "My name is Alice. Reply with OK."),
        };

        var first = await _chat.GetResponseAsync(history, cancellationToken: ct);
        history.AddRange(first.Messages);
        history.Add(new ChatMessage(ChatRole.User, "What is my name? Answer with just the name."));

        var second = await _chat.GetResponseAsync(history, cancellationToken: ct);

        Assert.That(second.Text, Does.Contain("Alice").IgnoreCase);
    }

    [Test]
    public async Task OllamaChatClient_CallsRequestedToolWithCorrectArgument()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        Func<string, string> weather = GetWeather;
        var tool = AIFunctionFactory.Create(weather, "get_weather", "Gets the current weather for a city.");
        var options = new ChatOptions { Tools = [tool] };

        var response = await _chat.GetResponseAsync(
            "What is the weather in Paris? Use the get_weather tool.",
            options,
            ct);

        var call = response.Messages
            .SelectMany(m => m.Contents)
            .OfType<FunctionCallContent>()
            .FirstOrDefault(c => c.Name == "get_weather");

        Assert.That(call, Is.Not.Null, "Model did not request the get_weather tool.");
        Assert.That(call!.Arguments, Is.Not.Null);
        Assert.That(call.Arguments!.Values.Select(v => v?.ToString() ?? string.Empty),
            Has.Some.Contains("Paris").IgnoreCase);
        TestContext.Out.WriteLine($"Tool call: {call.Name}({string.Join(", ", call.Arguments!.Select(kv => $"{kv.Key}={kv.Value}"))})");
    }

    [Test]
    public async Task OllamaChatClient_ReturnsStructuredJson()
    {
        var ct = TestContext.CurrentContext.CancellationToken;

        var result = await _chat.GetResponseAsync<CityInfo>(
            "What is the capital of France? Give the city and its country.",
            cancellationToken: ct);

        Assert.That(result.Result, Is.Not.Null);
        Assert.That(result.Result.City, Does.Contain("Paris").IgnoreCase);
        Assert.That(result.Result.Country, Does.Contain("France").IgnoreCase);
    }

    [Test]
    public async Task OllamaChatClient_UnknownModelFails()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var missing = new OllamaApiClient(new Uri(OllamaEndpoint), "does-not-exist:0b");

        Exception? caught = null;
        try
        {
            await missing.GetResponseAsync("ping", cancellationToken: ct);
        }
        catch (Exception ex)
        {
            caught = ex;
        }

        Assert.That(caught, Is.InstanceOf<HttpRequestException>());
        Assert.That(caught!.Message, Does.Contain("404"));
        TestContext.Out.WriteLine($"{caught.GetType().FullName}: {caught.Message}");
    }

    // ---- MyAgents runtime on top of the Ollama chat client ----

    [Test]
    public async Task MyAgentsRuntime_ReplyContainsPong()
    {
        var session = CreateSession(_chat, "smoke-session-1");
        var messages = new List<AgentMessage>
        {
            new("user", "Reply with the single word: pong", null, null, null, null),
        };

        var result = await session.InvokeAsync(messages, TestContext.CurrentContext.CancellationToken);

        var assistant = result.Output.Where(m => m.Role == "assistant").ToList();
        Assert.That(assistant, Is.Not.Empty, "No assistant message in the turn output.");
        Assert.That(assistant.Select(m => m.Content), Has.Some.Contains("pong").IgnoreCase);
        TestContext.Out.WriteLine($"Assistant content: {assistant[0].Content}");
    }

    [Test]
    public async Task MyAgentsRuntime_StreamingTurnProducesOutput()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var session = CreateSession(_chat, "smoke-session-2");
        var messages = new List<AgentMessage>
        {
            new("user", "Reply with the single word: pong", null, null, null, null),
        };

        AgentTurnResult? last = null;
        var count = 0;
        await foreach (var update in session.InvokeStreamingAsync(messages, ct))
        {
            last = update;
            count++;
        }

        Assert.That(count, Is.GreaterThan(0), "Streaming turn yielded no results.");
        Assert.That(last!.Output, Is.Not.Empty);
        TestContext.Out.WriteLine($"Streaming results: {count}");
    }

    private static string GetWeather(string city) => $"Sunny and 22 C in {city}.";
}
