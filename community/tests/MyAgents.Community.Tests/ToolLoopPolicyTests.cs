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
public sealed class ToolLoopPolicyTests
{
    [Test]
    public void ToolLoopPolicy_defaults_disable_both_checks_and_abort_on_a_limit()
    {
        var policy = new ToolLoopPolicy();

        Assert.Multiple(() =>
        {
            Assert.That(policy.MaxCallsPerTool, Is.Zero);
            Assert.That(policy.MaxIdenticalToolCalls, Is.Zero);
            Assert.That(policy.ExitBehavior, Is.EqualTo(ToolLoopExitBehavior.Error));
        });
    }

    [Test]
    public void ToolLoopPolicy_Validate_rejects_out_of_range_values()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolLoopPolicy { MaxCallsPerTool = -1 }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolLoopPolicy { MaxIdenticalToolCalls = -1 }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new ToolLoopPolicy { ExitBehavior = (ToolLoopExitBehavior)42 }.Validate());
        });
    }

    [Test]
    public void Runtime_options_do_not_apply_a_loop_policy_by_default()
    {
        Assert.That(new ChatClientRuntimeOptions().DefaultToolLoopPolicy, Is.Null);
    }

    [Test]
    public void ToolLoopGuard_returns_null_while_within_the_limits()
    {
        var guard = new ToolLoopGuard(new ToolLoopPolicy { MaxCallsPerTool = 2, MaxIdenticalToolCalls = 2 });

        Assert.Multiple(() =>
        {
            Assert.That(guard.Record("echo", "{}"), Is.Null);
            Assert.That(guard.Record("echo", "{}"), Is.Null);
        });
    }

    [Test]
    public void ToolLoopGuard_trips_MaxCallsPerTool_on_the_first_call_past_the_limit()
    {
        var guard = new ToolLoopGuard(new ToolLoopPolicy { MaxCallsPerTool = 2 });

        guard.Record("echo", "{\"a\":1}");
        guard.Record("echo", "{\"a\":2}");
        var reason = guard.Record("echo", "{\"a\":3}");

        Assert.That(reason, Does.Contain("'echo'").And.Contain("limit of 2"));
    }

    [Test]
    public void ToolLoopGuard_trips_MaxIdenticalToolCalls_only_for_identical_arguments()
    {
        var guard = new ToolLoopGuard(new ToolLoopPolicy { MaxIdenticalToolCalls = 2 });

        Assert.Multiple(() =>
        {
            Assert.That(guard.Record("echo", "{\"a\":1}"), Is.Null);
            Assert.That(guard.Record("echo", "{\"a\":1}"), Is.Null);
            Assert.That(guard.Record("echo", "{\"a\":2}"), Is.Null);
            Assert.That(guard.Record("echo", "{\"a\":1}"), Does.Contain("identical arguments"));
        });
    }

    [Test]
    public void ToolLoopGuard_tracks_tools_independently()
    {
        var guard = new ToolLoopGuard(new ToolLoopPolicy { MaxCallsPerTool = 1 });

        Assert.Multiple(() =>
        {
            Assert.That(guard.Record("echo", "{}"), Is.Null);
            Assert.That(guard.Record("search", "{}"), Is.Null);
            Assert.That(guard.Record("echo", "{}"), Is.Not.Null);
        });
    }

    [Test]
    public void ToolLoopGuard_zero_disables_each_check()
    {
        var guard = new ToolLoopGuard(new ToolLoopPolicy());

        Assert.Multiple(() =>
        {
            for (var i = 0; i < 10; i++)
            {
                Assert.That(guard.Record("echo", "{}"), Is.Null);
            }
        });
    }

    [Test]
    public void ToolErrorPayload_CreateLoopLimit_marks_the_failure_as_terminal()
    {
        var payload = JsonDocument.Parse(ToolErrorPayload.CreateLoopLimit("echo", "Too many calls.")).RootElement;

        Assert.Multiple(() =>
        {
            Assert.That(payload.GetProperty("error").GetBoolean(), Is.True);
            Assert.That(payload.GetProperty("type").GetString(), Is.EqualTo("ToolLoopLimit"));
            Assert.That(payload.GetProperty("tool").GetString(), Is.EqualTo("echo"));
            Assert.That(payload.GetProperty("retryable").GetBoolean(), Is.False);
            Assert.That(payload.GetProperty("message").GetString(), Does.Contain("Too many calls."));
        });
    }

    [Test]
    public void Runtime_aborts_the_turn_when_the_loop_limit_is_exceeded()
    {
        var client = new RecordingChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "echo"));
        client.EnqueueResponse(ToolCallResponse("call-2", "echo"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        var tool = new CountingTool();
        var session = CreateSession(provider, client, new ChatClientRuntimeOptions
        {
            DefaultToolLoopPolicy = new ToolLoopPolicy { MaxCallsPerTool = 1 },
        }, tool);

        var error = Assert.ThrowsAsync<ToolLoopLimitExceededException>(async () =>
            await session.InvokeAsync([AgentMessage.FromText("user", "call echo")]));

        Assert.Multiple(() =>
        {
            Assert.That(error!.ToolName, Is.EqualTo("echo"));
            Assert.That(error.Message, Does.Contain("limit of 1"));
            Assert.That(tool.CallCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Runtime_ends_the_turn_and_disables_tools_when_configured()
    {
        var client = new RecordingChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "echo"));
        client.EnqueueResponse(ToolCallResponse("call-2", "echo"));
        client.EnqueueResponse(TextResponse("final answer"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        var tool = new CountingTool();
        var session = CreateSession(provider, client, new ChatClientRuntimeOptions
        {
            DefaultToolLoopPolicy = new ToolLoopPolicy
            {
                MaxCallsPerTool = 1,
                ExitBehavior = ToolLoopExitBehavior.End,
            },
        }, tool);

        var result = await session.InvokeAsync([AgentMessage.FromText("user", "call echo")]);

        var loopLimitPayload = LastToolResultPayload(client);
        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Single().Content, Is.EqualTo("final answer"));
            Assert.That(tool.CallCount, Is.EqualTo(1));
            Assert.That(client.Options[^1]!.ToolMode, Is.InstanceOf<NoneChatToolMode>());
            Assert.That(loopLimitPayload.GetProperty("type").GetString(), Is.EqualTo("ToolLoopLimit"));
        });
    }

    [Test]
    public async Task Runtime_continues_the_loop_when_the_exit_behavior_is_continue()
    {
        var client = new RecordingChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "echo"));
        client.EnqueueResponse(ToolCallResponse("call-2", "echo"));
        client.EnqueueResponse(TextResponse("done"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        var tool = new CountingTool();
        var session = CreateSession(provider, client, new ChatClientRuntimeOptions
        {
            DefaultToolLoopPolicy = new ToolLoopPolicy
            {
                MaxCallsPerTool = 1,
                ExitBehavior = ToolLoopExitBehavior.Continue,
            },
        }, tool);

        var result = await session.InvokeAsync([AgentMessage.FromText("user", "call echo")]);

        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Single().Content, Is.EqualTo("done"));
            Assert.That(tool.CallCount, Is.EqualTo(2));
            Assert.That(result.Telemetry.ToolCalls, Is.EqualTo(2));
        });
    }

    [Test]
    public void Middleware_aborts_the_turn_when_the_loop_limit_is_exceeded()
    {
        var middleware = new FunctionCallingMiddleware(
            toolLoopPolicy: new ToolLoopPolicy { MaxCallsPerTool = 1 });
        var tool = new CountingTool();

        var error = Assert.ThrowsAsync<ToolLoopLimitExceededException>(async () =>
            await middleware.InvokeAsync(
                CreateTurnContext(tool),
                (_, _) => ValueTask.FromResult(Envelope("echo"))));

        Assert.Multiple(() =>
        {
            Assert.That(error!.ToolName, Is.EqualTo("echo"));
            Assert.That(tool.CallCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Middleware_ends_the_loop_and_reports_the_limit_to_the_model()
    {
        var middleware = new FunctionCallingMiddleware(
            toolLoopPolicy: new ToolLoopPolicy
            {
                MaxCallsPerTool = 1,
                ExitBehavior = ToolLoopExitBehavior.End,
            });
        var tool = new CountingTool();
        var contexts = new List<AgentTurnContext>();
        var turn = 0;

        var result = await middleware.InvokeAsync(
            CreateTurnContext(tool),
            (context, _) =>
            {
                contexts.Add(context);
                return ValueTask.FromResult(turn++ < 2
                    ? Envelope("echo")
                    : new AgentTurnResult(
                        [AgentMessage.FromText("assistant", "final answer")],
                        new AgentTurnTelemetry(TimeSpan.Zero)));
            });

        var loopLimitMessage = contexts[2].Messages.Last();
        var payload = JsonDocument.Parse(loopLimitMessage.Content).RootElement;
        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Single().Content, Is.EqualTo("final answer"));
            Assert.That(tool.CallCount, Is.EqualTo(1));
            Assert.That(loopLimitMessage.Role, Is.EqualTo("tool"));
            Assert.That(payload.GetProperty("type").GetString(), Is.EqualTo("ToolLoopLimit"));
        });
    }

    [Test]
    public async Task Middleware_continues_the_loop_when_the_exit_behavior_is_continue()
    {
        var middleware = new FunctionCallingMiddleware(
            toolLoopPolicy: new ToolLoopPolicy
            {
                MaxCallsPerTool = 1,
                ExitBehavior = ToolLoopExitBehavior.Continue,
            });
        var tool = new CountingTool();
        var turn = 0;

        var result = await middleware.InvokeAsync(
            CreateTurnContext(tool),
            (_, _) => ValueTask.FromResult(turn++ < 2
                ? Envelope("echo")
                : new AgentTurnResult(
                    [AgentMessage.FromText("assistant", "done")],
                    new AgentTurnTelemetry(TimeSpan.Zero))));

        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Single().Content, Is.EqualTo("done"));
            Assert.That(tool.CallCount, Is.EqualTo(2));
            Assert.That(result.Telemetry.ToolCalls, Is.EqualTo(2));
        });
    }

    [Test]
    public void Middleware_rejects_an_invalid_loop_policy()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FunctionCallingMiddleware(toolLoopPolicy: new ToolLoopPolicy { MaxCallsPerTool = -1 }));
    }

    private static AgentTurnResult Envelope(string toolName)
        => new(
            [AgentMessage.FromText("assistant", $$"""{ "type": "function_call", "name": "{{toolName}}", "arguments": {} }""")],
            new AgentTurnTelemetry(TimeSpan.Zero));

    private static AgentTurnContext CreateTurnContext(params ITool[] tools)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ToolCatalog(tools));
        return new AgentTurnContext(
            "loop-policy-session",
            [AgentMessage.FromText("user", "call a tool")],
            new AgentTurnServices(services.BuildServiceProvider()));
    }

    private static IAgentSession CreateSession(
        IServiceProvider services,
        RecordingChatClient client,
        ChatClientRuntimeOptions options,
        params ITool[] tools)
    {
        var runtime = new ChatClientRuntime(client, Options.Create(options));
        return new DefaultAgentSessionFactory(runtime, services)
            .CreateSessionAsync("loop-policy-session", new AgentDefinition("agent", [new StaticToolsFeature(tools)]))
            .GetAwaiter()
            .GetResult();
    }

    private static JsonElement LastToolResultPayload(RecordingChatClient client)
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

    private sealed class StaticToolsFeature(ITool[] tools) : IAgentFeature
    {
        public void Contribute(AgentAssembly assembly)
        {
            foreach (var tool in tools)
                assembly.Tools.Add(tool);
        }
    }

    private sealed class CountingTool : ITool
    {
        public int CallCount { get; private set; }

        public string Name => "echo";

        public string? Description => "Counts invocations.";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return ValueTask.FromResult("echoed");
        }
    }

    private sealed class RecordingChatClient : IChatClient
    {
        private readonly Queue<ChatResponse> _responses = new();

        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public List<ChatOptions?> Options { get; } = [];

        public void EnqueueResponse(ChatResponse response) => _responses.Enqueue(response);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToArray());
            Options.Add(options);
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
