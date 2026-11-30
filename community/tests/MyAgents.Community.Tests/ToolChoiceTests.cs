using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyAgents.Core;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class ToolChoiceTests
{
    private ServiceProvider _provider = null!;

    [SetUp]
    public void SetUp() => _provider = new ServiceCollection().BuildServiceProvider();

    [TearDown]
    public void TearDown() => _provider.Dispose();

    [Test]
    public void DefaultToolChoice_is_null_by_default()
        => Assert.That(new ChatClientRuntimeOptions().DefaultToolChoice, Is.Null);

    [Test]
    public void AgentToolChoice_factories_produce_distinct_choices()
    {
        Assert.Multiple(() =>
        {
            Assert.That(AgentToolChoice.Auto, Is.InstanceOf<AgentToolChoice.AutoChoice>());
            Assert.That(AgentToolChoice.None, Is.InstanceOf<AgentToolChoice.NoneChoice>());
            Assert.That(AgentToolChoice.Required, Is.InstanceOf<AgentToolChoice.RequiredChoice>());
            Assert.That(AgentToolChoice.ForTool("weather"), Is.EqualTo(new AgentToolChoice.SpecificToolChoice("weather")));
            Assert.That(AgentToolChoice.ForTool("weather").ToString(), Is.EqualTo("tool:weather"));
            Assert.That(AgentToolChoice.Required.ToString(), Is.EqualTo("required"));
        });
    }

    [Test]
    public void AgentToolChoiceCapability_exposes_a_stable_id()
    {
        var capability = new AgentToolChoiceCapability(AgentToolChoice.Required);

        Assert.Multiple(() =>
        {
            Assert.That(capability.Id, Is.EqualTo("agent.tool-choice"));
            Assert.That(capability.Description, Does.Contain("required"));
        });
    }

    [Test]
    public void ForTool_rejects_a_blank_tool_name()
        => Assert.Throws<ArgumentException>(() => AgentToolChoice.ForTool(" "));

    [Test]
    public async Task Tool_mode_is_left_unset_when_no_choice_is_configured()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(TextResponse("done"));
        await using var session = await CreateSessionAsync(client, new ChatClientRuntimeOptions(), new EchoTool());

        await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);

        Assert.That(client.Options[0].ToolMode, Is.Null);
    }

    [Test]
    public async Task Runtime_default_tool_choice_is_forwarded_to_the_provider()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(TextResponse("done"));
        await using var session = await CreateSessionAsync(
            client,
            new ChatClientRuntimeOptions { DefaultToolChoice = AgentToolChoice.Required },
            new EchoTool());

        await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);

        Assert.That(client.Options[0].ToolMode, Is.InstanceOf<RequiredChatToolMode>());
    }

    [Test]
    public async Task None_tool_choice_is_forwarded_to_the_provider()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(TextResponse("done"));
        await using var session = await CreateSessionAsync(
            client,
            new ChatClientRuntimeOptions { DefaultToolChoice = AgentToolChoice.None },
            new EchoTool());

        await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);

        Assert.That(client.Options[0].ToolMode, Is.InstanceOf<NoneChatToolMode>());
    }

    [Test]
    public async Task Specific_tool_choice_is_forwarded_to_the_provider()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(TextResponse("done"));
        await using var session = await CreateSessionAsync(
            client,
            new ChatClientRuntimeOptions { DefaultToolChoice = AgentToolChoice.ForTool("echo") },
            new EchoTool());

        await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);

        var mode = client.Options[0].ToolMode as RequiredChatToolMode;
        Assert.That(mode, Is.Not.Null);
        Assert.That(mode!.RequiredFunctionName, Is.EqualTo("echo"));
    }

    [Test]
    public async Task Per_turn_choice_overrides_the_runtime_default()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(TextResponse("done"));
        await using var session = await CreateSessionAsync(
            client,
            new ChatClientRuntimeOptions { DefaultToolChoice = AgentToolChoice.None },
            new EchoTool());

        await session.InvokeAsync(
            [AgentMessage.FromText("user", "hi")],
            context => context.Capabilities.Set(AgentToolChoice.Required));

        Assert.That(client.Options[0].ToolMode, Is.InstanceOf<RequiredChatToolMode>());
    }

    [Test]
    public async Task Session_capability_overrides_the_runtime_default()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(TextResponse("done"));
        await using var session = await CreateSessionAsync(
            client,
            new ChatClientRuntimeOptions { DefaultToolChoice = AgentToolChoice.None },
            [new AgentToolChoiceCapability(AgentToolChoice.Required)],
            new EchoTool());

        await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);

        Assert.That(client.Options[0].ToolMode, Is.InstanceOf<RequiredChatToolMode>());
    }

    [Test]
    public async Task Tool_mode_is_not_set_when_the_agent_declares_no_tools()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(TextResponse("done"));
        await using var session = await CreateSessionAsync(
            client,
            new ChatClientRuntimeOptions { DefaultToolChoice = AgentToolChoice.Required });

        await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);

        Assert.Multiple(() =>
        {
            Assert.That(client.Options[0].Tools, Is.Null);
            Assert.That(client.Options[0].ToolMode, Is.Null);
        });
    }

    [Test]
    public async Task Middleware_skips_tool_envelopes_when_the_turn_disallows_tools()
    {
        var tool = new EchoTool();
        var middleware = new FunctionCallingMiddleware();
        var context = CreateTurnContext(tool);
        context.Capabilities.Set(AgentToolChoice.None);

        var result = await middleware.InvokeAsync(
            context,
            (_, _) => ValueTask.FromResult(new AgentTurnResult(
                [AgentMessage.FromText("assistant", """{ "type": "function_call", "name": "echo", "arguments": {} }""")],
                new AgentTurnTelemetry(TimeSpan.Zero))));

        Assert.Multiple(() =>
        {
            Assert.That(tool.CallCount, Is.Zero);
            Assert.That(result.Telemetry.ToolCalls, Is.Zero);
            Assert.That(result.Output.Single().Content, Does.Contain("function_call"));
        });
    }

    private static AgentTurnContext CreateTurnContext(params ITool[] tools)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ToolCatalog(tools));
        return new AgentTurnContext(
            "tool-choice-session",
            [AgentMessage.FromText("user", "hi")],
            new AgentTurnServices(services.BuildServiceProvider()));
    }

    private Task<IAgentSession> CreateSessionAsync(
        QueuedChatClient client,
        ChatClientRuntimeOptions options,
        params ITool[] tools)
        => CreateSessionAsync(client, options, capabilities: null, tools);

    private async Task<IAgentSession> CreateSessionAsync(
        QueuedChatClient client,
        ChatClientRuntimeOptions options,
        IReadOnlyList<IAgentCapability>? capabilities,
        params ITool[] tools)
    {
        var runtime = new ChatClientRuntime(client, Options.Create(options));
        return await new DefaultAgentSessionFactory(runtime, _provider).CreateSessionAsync(
            "tool-choice-session",
            new AgentDefinition("agent", [new StaticToolsFeature(tools)], Capabilities: capabilities));
    }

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
        public int CallCount { get; private set; }

        public string Name => "echo";
        public string? Description => "Echoes a fixed value.";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return ValueTask.FromResult("echoed");
        }
    }

    private sealed class QueuedChatClient : IChatClient
    {
        private readonly Queue<ChatResponse> _responses = new();

        public List<ChatOptions> Options { get; } = [];

        public void EnqueueResponse(ChatResponse response) => _responses.Enqueue(response);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Options.Add(options ?? new ChatOptions());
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
