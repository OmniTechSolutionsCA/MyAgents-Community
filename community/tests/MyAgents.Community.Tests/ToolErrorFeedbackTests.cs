using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyAgents.Core;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class ToolErrorFeedbackTests
{
    [Test]
    public void ToolErrorMode_defaults_to_throw()
    {
        var options = new ChatClientRuntimeOptions();

        Assert.Multiple(() =>
        {
            Assert.That(options.ToolErrorMode, Is.EqualTo(ToolErrorMode.Throw));
            Assert.That(options.IncludeToolErrorDetails, Is.False);
        });
    }

    [Test]
    public void ToolErrorPayload_omits_details_by_default()
    {
        var payload = JsonDocument.Parse(
            ToolErrorPayload.Create("weather", new InvalidOperationException("boom"))).RootElement;

        Assert.Multiple(() =>
        {
            Assert.That(payload.GetProperty("error").GetBoolean(), Is.True);
            Assert.That(payload.GetProperty("tool").GetString(), Is.EqualTo("weather"));
            Assert.That(payload.GetProperty("type").GetString(), Is.EqualTo("InvalidOperationException"));
            Assert.That(payload.GetProperty("message").GetString(), Is.EqualTo("boom"));
            Assert.That(payload.TryGetProperty("details", out _), Is.False);
        });
    }

    [Test]
    public void ToolErrorPayload_includes_details_when_requested()
    {
        var payload = JsonDocument.Parse(
            ToolErrorPayload.Create("weather", new InvalidOperationException("boom"), includeDetails: true)).RootElement;

        Assert.That(payload.GetProperty("details").GetString(), Does.Contain("InvalidOperationException"));
    }

    [Test]
    public async Task ReturnToModel_surfaces_the_failure_to_the_model_and_completes_the_turn()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-fail", "fail"));
        client.EnqueueResponse(TextResponse("recovered"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(
            provider,
            client,
            new ChatClientRuntimeOptions { ToolErrorMode = ToolErrorMode.ReturnToModel },
            new FailingTool());

        var result = await session.InvokeAsync([AgentMessage.FromText("user", "call fail")]);

        var payload = LastToolResultPayload(client);
        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Single().Content, Is.EqualTo("recovered"));
            Assert.That(result.Telemetry.ToolCalls, Is.EqualTo(1));
            Assert.That(payload.GetProperty("error").GetBoolean(), Is.True);
            Assert.That(payload.GetProperty("tool").GetString(), Is.EqualTo("fail"));
            Assert.That(payload.GetProperty("type").GetString(), Is.EqualTo("InvalidOperationException"));
            Assert.That(payload.GetProperty("message").GetString(), Is.EqualTo("example tool failure"));
            Assert.That(payload.TryGetProperty("details", out _), Is.False);
        });
    }

    [Test]
    public async Task ReturnToModel_includes_details_when_configured()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-fail", "fail"));
        client.EnqueueResponse(TextResponse("recovered"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(
            provider,
            client,
            new ChatClientRuntimeOptions
            {
                ToolErrorMode = ToolErrorMode.ReturnToModel,
                IncludeToolErrorDetails = true,
            },
            new FailingTool());

        await session.InvokeAsync([AgentMessage.FromText("user", "call fail")]);

        Assert.That(
            LastToolResultPayload(client).GetProperty("details").GetString(),
            Does.Contain("example tool failure"));
    }

    [Test]
    public async Task Throw_mode_still_propagates_tool_failures()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-fail", "fail"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(
            provider,
            client,
            new ChatClientRuntimeOptions(),
            new FailingTool());

        var error = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await session.InvokeAsync([AgentMessage.FromText("user", "call fail")]));

        Assert.That(error!.Message, Is.EqualTo("example tool failure"));
    }

    [Test]
    public async Task ReturnToModel_still_propagates_cancellation()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-cancel", "cancel"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(
            provider,
            client,
            new ChatClientRuntimeOptions { ToolErrorMode = ToolErrorMode.ReturnToModel },
            new CancellingTool());

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await session.InvokeAsync([AgentMessage.FromText("user", "call cancel")]));
    }

    [Test]
    public async Task ReturnToModel_preserves_sibling_results_in_a_parallel_batch()
    {
        var echo = new EchoTool();
        var client = new QueuedChatClient();
        client.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("call-ok", "echo", new Dictionary<string, object?>()),
            new FunctionCallContent("call-fail", "fail", new Dictionary<string, object?>()),
        ])));
        client.EnqueueResponse(TextResponse("recovered"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(
            provider,
            client,
            new ChatClientRuntimeOptions { ToolErrorMode = ToolErrorMode.ReturnToModel },
            echo,
            new FailingTool());

        var result = await session.InvokeAsync([AgentMessage.FromText("user", "call both")]);

        var toolResults = client.Requests[1]
            .SelectMany(static m => m.Contents.OfType<FunctionResultContent>())
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Single().Content, Is.EqualTo("recovered"));
            Assert.That(toolResults, Has.Length.EqualTo(2));
            Assert.That(toolResults[0].CallId, Is.EqualTo("call-ok"));
            Assert.That(toolResults[0].Result, Is.EqualTo("echoed"));
            Assert.That(toolResults[1].CallId, Is.EqualTo("call-fail"));
            Assert.That(toolResults[1].Result!.ToString(), Does.Contain("\"error\":true"));
        });
    }

    [Test]
    public async Task ReturnToModel_still_reports_the_failure_to_observers()
    {
        var observer = new RecordingToolObserver();
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-fail", "fail"));
        client.EnqueueResponse(TextResponse("recovered"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(
            provider,
            client,
            new ChatClientRuntimeOptions { ToolErrorMode = ToolErrorMode.ReturnToModel },
            [new FailingTool()],
            observer: observer);

        await session.InvokeAsync([AgentMessage.FromText("user", "call fail")]);

        Assert.Multiple(() =>
        {
            Assert.That(observer.Results, Has.Count.EqualTo(1));
            Assert.That(observer.Results[0].Exception, Is.InstanceOf<InvalidOperationException>());
            Assert.That(observer.Results[0].Result, Is.Null);
        });
    }

    [Test]
    public async Task Middleware_returns_the_error_payload_to_the_model_when_configured()
    {
        var middleware = new FunctionCallingMiddleware(toolErrorMode: ToolErrorMode.ReturnToModel);
        var contexts = new List<AgentTurnContext>();
        var turn = 0;

        var result = await middleware.InvokeAsync(
            CreateTurnContext(new FailingTool()),
            (context, _) =>
            {
                contexts.Add(context);
                return ValueTask.FromResult(turn++ == 0
                    ? new AgentTurnResult(
                        [AgentMessage.FromText("assistant", """{ "type": "function_call", "name": "fail", "arguments": {} }""")],
                        new AgentTurnTelemetry(TimeSpan.Zero))
                    : new AgentTurnResult(
                        [AgentMessage.FromText("assistant", "recovered")],
                        new AgentTurnTelemetry(TimeSpan.Zero)));
            });

        var toolMessage = contexts[1].Messages.Last();
        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Single().Content, Is.EqualTo("recovered"));
            Assert.That(result.Telemetry.ToolCalls, Is.EqualTo(1));
            Assert.That(toolMessage.Role, Is.EqualTo("tool"));
            Assert.That(toolMessage.Content, Does.Contain("\"error\":true"));
            Assert.That(toolMessage.Content, Does.Contain("example tool failure"));
        });
    }

    [Test]
    public async Task Middleware_still_propagates_tool_failures_by_default()
    {
        var middleware = new FunctionCallingMiddleware();
        var turn = 0;

        var error = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await middleware.InvokeAsync(
                CreateTurnContext(new FailingTool()),
                (_, _) => ValueTask.FromResult(turn++ == 0
                    ? new AgentTurnResult(
                        [AgentMessage.FromText("assistant", """{ "type": "function_call", "name": "fail", "arguments": {} }""")],
                        new AgentTurnTelemetry(TimeSpan.Zero))
                    : new AgentTurnResult(
                        [AgentMessage.FromText("assistant", "recovered")],
                        new AgentTurnTelemetry(TimeSpan.Zero)))));

        Assert.That(error!.Message, Is.EqualTo("example tool failure"));
    }

    private static AgentTurnContext CreateTurnContext(params ITool[] tools)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ToolCatalog(tools));
        return new AgentTurnContext(
            "middleware-session",
            [AgentMessage.FromText("user", "call fail")],
            new AgentTurnServices(services.BuildServiceProvider()));
    }

    private static async Task<IAgentSession> CreateSessionAsync(
        IServiceProvider services,
        QueuedChatClient client,
        ChatClientRuntimeOptions options,
        params ITool[] tools)
        => await CreateSessionAsync(services, client, options, tools, observer: null);

    private static async Task<IAgentSession> CreateSessionAsync(
        IServiceProvider services,
        QueuedChatClient client,
        ChatClientRuntimeOptions options,
        ITool[] tools,
        IToolCallObserver? observer)
    {
        var runtime = new ChatClientRuntime(client, Options.Create(options));
        return await new DefaultAgentSessionFactory(runtime, services)
            .CreateSessionAsync("error-session", new AgentDefinition("agent", [new StaticToolsFeature(tools, observer)]));
    }

    private static JsonElement LastToolResultPayload(QueuedChatClient client)
    {
        var result = client.Requests[^1]
            .SelectMany(static m => m.Contents.OfType<FunctionResultContent>())
            .Last()
            .Result;
        return JsonDocument.Parse(result!.ToString()!).RootElement;
    }

    private static ChatResponse ToolCallResponse(string callId, string toolName)
        => new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, toolName, new Dictionary<string, object?>())]));

    private static ChatResponse TextResponse(string text)
        => new(new ChatMessage(ChatRole.Assistant, [new TextContent(text)]));

    private sealed class StaticToolsFeature(ITool[] tools, IToolCallObserver? observer) : IAgentFeature
    {
        public void Contribute(AgentAssembly assembly)
        {
            foreach (var tool in tools)
                assembly.Tools.Add(tool);
            if (observer is not null)
                assembly.ToolObservers.Add(observer);
        }
    }

    private sealed class EchoTool : ITool
    {
        public string Name => "echo";
        public string? Description => "Echoes a fixed value.";
        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
            => ValueTask.FromResult("echoed");
    }

    private sealed class FailingTool : ITool
    {
        public string Name => "fail";
        public string? Description => "Always fails.";
        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("example tool failure");
    }

    private sealed class CancellingTool : ITool
    {
        public string Name => "cancel";
        public string? Description => "Always cancels.";
        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
            => throw new OperationCanceledException("tool cancelled");
    }

    private sealed class RecordingToolObserver : IToolCallObserver
    {
        public List<ToolResultObservation> Results { get; } = [];

        public ValueTask OnToolCallingAsync(ToolCallObservation call, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask OnToolCalledAsync(ToolResultObservation result, CancellationToken cancellationToken = default)
        {
            Results.Add(result);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class QueuedChatClient : IChatClient
    {
        private readonly Queue<ChatResponse> _responses = new();

        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public void EnqueueResponse(ChatResponse response) => _responses.Enqueue(response);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToArray());
            return Task.FromResult(_responses.Dequeue());
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
