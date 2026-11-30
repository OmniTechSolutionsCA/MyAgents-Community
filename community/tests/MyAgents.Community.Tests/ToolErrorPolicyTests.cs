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
public sealed class ToolErrorPolicyTests
{
    [Test]
    public void ToolErrorPolicy_defaults_match_the_runtime_defaults()
    {
        var policy = new ToolErrorPolicy();

        Assert.Multiple(() =>
        {
            Assert.That(policy.Mode, Is.EqualTo(ToolErrorMode.Throw));
            Assert.That(policy.IncludeDetails, Is.False);
            Assert.That(policy.MaxConsecutiveErrors, Is.EqualTo(3));
        });
    }

    [Test]
    public void Runtime_options_default_to_recovering_from_unknown_tools()
    {
        var options = new ChatClientRuntimeOptions();

        Assert.Multiple(() =>
        {
            Assert.That(options.TerminateOnUnknownTool, Is.False);
            Assert.That(options.MaxConsecutiveToolErrors, Is.EqualTo(3));
            Assert.That(options.DefaultToolRetryPolicy, Is.Null);
        });
    }

    [Test]
    public void ToolErrorPayload_marks_only_retryable_failures_as_retryable()
    {
        var retryable = Parse(ToolErrorPayload.Create("t", new ToolFailureException("transient", retryable: true)));
        var terminal = Parse(ToolErrorPayload.Create("t", new ToolFailureException("permanent")));
        var plain = Parse(ToolErrorPayload.Create("t", new InvalidOperationException("boom")));

        Assert.Multiple(() =>
        {
            Assert.That(retryable.GetProperty("retryable").GetBoolean(), Is.True);
            Assert.That(terminal.GetProperty("retryable").GetBoolean(), Is.False);
            Assert.That(plain.GetProperty("retryable").GetBoolean(), Is.False);
        });
    }

    [Test]
    public void ToolErrorPayload_CreateNotFound_lists_the_available_tools()
    {
        var payload = Parse(ToolErrorPayload.CreateNotFound("missing", ["echo", "search"]));

        Assert.Multiple(() =>
        {
            Assert.That(payload.GetProperty("error").GetBoolean(), Is.True);
            Assert.That(payload.GetProperty("type").GetString(), Is.EqualTo("UnknownTool"));
            Assert.That(payload.GetProperty("tool").GetString(), Is.EqualTo("missing"));
            Assert.That(payload.GetProperty("retryable").GetBoolean(), Is.True);
            Assert.That(
                payload.GetProperty("availableTools").EnumerateArray().Select(static e => e.GetString()),
                Is.EqualTo(new[] { "echo", "search" }));
        });
    }

    [Test]
    public async Task Runtime_returns_unknown_tool_feedback_listing_the_registered_tools()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-unknown", "missing"));
        client.EnqueueResponse(TextResponse("recovered"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(
            provider,
            client,
            new ChatClientRuntimeOptions(),
            new EchoTool());

        await session.InvokeAsync([AgentMessage.FromText("user", "call a tool")]);

        var payload = LastToolResultPayload(client);
        Assert.Multiple(() =>
        {
            Assert.That(payload.GetProperty("type").GetString(), Is.EqualTo("UnknownTool"));
            Assert.That(
                payload.GetProperty("availableTools").EnumerateArray().Select(static e => e.GetString()),
                Is.EqualTo(new[] { "echo" }));
        });
    }

    [Test]
    public async Task Runtime_aborts_when_the_consecutive_error_budget_is_exhausted()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "fail"));
        client.EnqueueResponse(ToolCallResponse("call-2", "fail"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(
            provider,
            client,
            new ChatClientRuntimeOptions
            {
                ToolErrorMode = ToolErrorMode.ReturnToModel,
                MaxConsecutiveToolErrors = 2,
            },
            new FailingTool());

        var error = Assert.ThrowsAsync<ToolErrorBudgetExceededException>(async () =>
            await session.InvokeAsync([AgentMessage.FromText("user", "call fail")]));

        Assert.Multiple(() =>
        {
            Assert.That(error!.ToolName, Is.EqualTo("fail"));
            Assert.That(error.MaxConsecutiveErrors, Is.EqualTo(2));
            Assert.That(error.InnerException, Is.InstanceOf<InvalidOperationException>());
        });
    }

    [Test]
    public async Task Runtime_resets_the_error_budget_after_a_successful_call()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "flaky"));
        client.EnqueueResponse(ToolCallResponse("call-2", "flaky"));
        client.EnqueueResponse(ToolCallResponse("call-3", "flaky"));
        client.EnqueueResponse(ToolCallResponse("call-4", "flaky"));
        client.EnqueueResponse(TextResponse("done"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(
            provider,
            client,
            new ChatClientRuntimeOptions
            {
                ToolErrorMode = ToolErrorMode.ReturnToModel,
                MaxConsecutiveToolErrors = 2,
            },
            new FlakyTool(failuresBeforeSuccess: 1));

        var result = await session.InvokeAsync([AgentMessage.FromText("user", "call flaky")]);

        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Single().Content, Is.EqualTo("done"));
            Assert.That(result.Telemetry.ToolCalls, Is.EqualTo(4));
        });
    }

    [Test]
    public async Task Runtime_applies_a_per_tool_error_policy_override()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-fail", "fail"));
        var registry = new ToolPolicyRegistry()
            .SetError("fail", new ToolErrorPolicy(ToolErrorMode.Throw));
        using var provider = new ServiceCollection()
            .AddSingleton(registry)
            .BuildServiceProvider();
        await using var session = await CreateSessionAsync(
            provider,
            client,
            new ChatClientRuntimeOptions { ToolErrorMode = ToolErrorMode.ReturnToModel },
            new FailingTool());

        var error = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await session.InvokeAsync([AgentMessage.FromText("user", "call fail")]));

        Assert.That(error!.Message, Is.EqualTo("example tool failure"));
    }

    [Test]
    public async Task Runtime_per_tool_override_can_opt_a_tool_into_error_feedback()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-fail", "fail"));
        client.EnqueueResponse(TextResponse("recovered"));
        var registry = new ToolPolicyRegistry()
            .SetError("fail", new ToolErrorPolicy(ToolErrorMode.ReturnToModel));
        using var provider = new ServiceCollection()
            .AddSingleton(registry)
            .BuildServiceProvider();
        await using var session = await CreateSessionAsync(
            provider,
            client,
            new ChatClientRuntimeOptions(),
            new FailingTool());

        var result = await session.InvokeAsync([AgentMessage.FromText("user", "call fail")]);

        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Single().Content, Is.EqualTo("recovered"));
            Assert.That(LastToolResultPayload(client).GetProperty("error").GetBoolean(), Is.True);
        });
    }

    [Test]
    public async Task Middleware_returns_unknown_tool_feedback_to_the_model()
    {
        var middleware = new FunctionCallingMiddleware();
        var contexts = new List<AgentTurnContext>();
        var turn = 0;

        var result = await middleware.InvokeAsync(
            CreateTurnContext(new EchoTool()),
            (context, _) =>
            {
                contexts.Add(context);
                return ValueTask.FromResult(turn++ == 0
                    ? Envelope("missing")
                    : new AgentTurnResult(
                        [AgentMessage.FromText("assistant", "recovered")],
                        new AgentTurnTelemetry(TimeSpan.Zero)));
            });

        var toolMessage = contexts[1].Messages.Last();
        var payload = Parse(toolMessage.Content);
        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Single().Content, Is.EqualTo("recovered"));
            Assert.That(result.Telemetry.ToolCalls, Is.EqualTo(1));
            Assert.That(toolMessage.Role, Is.EqualTo("tool"));
            Assert.That(payload.GetProperty("type").GetString(), Is.EqualTo("UnknownTool"));
            Assert.That(
                payload.GetProperty("availableTools").EnumerateArray().Select(static e => e.GetString()),
                Is.EqualTo(new[] { "echo" }));
        });
    }

    [Test]
    public void Middleware_terminates_on_unknown_tool_when_configured()
    {
        var middleware = new FunctionCallingMiddleware(terminateOnUnknownTool: true);

        var error = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await middleware.InvokeAsync(
                CreateTurnContext(new EchoTool()),
                (_, _) => ValueTask.FromResult(Envelope("missing"))));

        Assert.That(error!.Message, Does.Contain("no matching tool was registered"));
    }

    [Test]
    public void Middleware_aborts_when_the_consecutive_error_budget_is_exhausted()
    {
        var middleware = new FunctionCallingMiddleware(
            toolErrorMode: ToolErrorMode.ReturnToModel,
            maxConsecutiveToolErrors: 2);

        var error = Assert.ThrowsAsync<ToolErrorBudgetExceededException>(async () =>
            await middleware.InvokeAsync(
                CreateTurnContext(new FailingTool()),
                (_, _) => ValueTask.FromResult(Envelope("fail"))));

        Assert.Multiple(() =>
        {
            Assert.That(error!.ToolName, Is.EqualTo("fail"));
            Assert.That(error.MaxConsecutiveErrors, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task Middleware_applies_a_per_tool_error_policy_override()
    {
        var registry = new ToolPolicyRegistry()
            .SetError("fail", new ToolErrorPolicy(ToolErrorMode.ReturnToModel));
        var middleware = new FunctionCallingMiddleware();
        var contexts = new List<AgentTurnContext>();
        var turn = 0;

        var result = await middleware.InvokeAsync(
            CreateTurnContext(registry, new FailingTool()),
            (context, _) =>
            {
                contexts.Add(context);
                return ValueTask.FromResult(turn++ == 0
                    ? Envelope("fail")
                    : new AgentTurnResult(
                        [AgentMessage.FromText("assistant", "recovered")],
                        new AgentTurnTelemetry(TimeSpan.Zero)));
            });

        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Single().Content, Is.EqualTo("recovered"));
            Assert.That(contexts[1].Messages.Last().Content, Does.Contain("example tool failure"));
        });
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private static AgentTurnResult Envelope(string toolName)
        => new(
            [AgentMessage.FromText("assistant", $$"""{ "type": "function_call", "name": "{{toolName}}", "arguments": {} }""")],
            new AgentTurnTelemetry(TimeSpan.Zero));

    private static AgentTurnContext CreateTurnContext(params ITool[] tools)
        => CreateTurnContext(registry: null, tools);

    private static AgentTurnContext CreateTurnContext(ToolPolicyRegistry? registry, params ITool[] tools)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ToolCatalog(tools));
        if (registry is not null)
            services.AddSingleton(registry);
        return new AgentTurnContext(
            "error-policy-session",
            [AgentMessage.FromText("user", "call a tool")],
            new AgentTurnServices(services.BuildServiceProvider()));
    }

    private static async Task<IAgentSession> CreateSessionAsync(
        IServiceProvider services,
        QueuedChatClient client,
        ChatClientRuntimeOptions options,
        params ITool[] tools)
    {
        var runtime = new ChatClientRuntime(client, Options.Create(options));
        return await new DefaultAgentSessionFactory(runtime, services)
            .CreateSessionAsync("error-policy-session", new AgentDefinition("agent", [new StaticToolsFeature(tools)]));
    }

    private static JsonElement LastToolResultPayload(QueuedChatClient client)
    {
        var result = client.Requests[^1]
            .SelectMany(static m => m.Contents.OfType<FunctionResultContent>())
            .Last()
            .Result;
        return Parse(result!.ToString()!);
    }

    private static ChatResponse ToolCallResponse(string callId, string toolName)
        => new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, toolName, new Dictionary<string, object?>())]));

    private static ChatResponse TextResponse(string text)
        => new(new ChatMessage(ChatRole.Assistant, [new TextContent(text)]));

    private sealed class StaticToolsFeature(ITool[] tools) : IAgentFeature
    {
        public void Contribute(AgentAssembly assembly)
        {
            foreach (var tool in tools)
                assembly.Tools.Add(tool);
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

    private sealed class FlakyTool(int failuresBeforeSuccess) : ITool
    {
        private int _remainingFailures = failuresBeforeSuccess;

        public string Name => "flaky";
        public string? Description => "Fails a fixed number of times before succeeding.";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
        {
            if (_remainingFailures > 0)
            {
                _remainingFailures--;
                throw new InvalidOperationException("transient tool failure");
            }

            return ValueTask.FromResult("flaky result");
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
