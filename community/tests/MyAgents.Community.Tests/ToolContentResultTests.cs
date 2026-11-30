using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MyAgents.Core;
using MyAgents.Core.Tools;
using MyAgents.Mcp;
using MyAgents.Runtime.Chat;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class ToolContentResultTests
{
    private static readonly byte[] s_imageBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Test]
    public async Task Runtime_forwards_rich_content_parts_from_a_content_tool()
    {
        var client = new RecordingChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "screenshot"));
        client.EnqueueResponse(TextResponse("done"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(provider, client, new ScreenshotTool());

        await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);

        var result = (FunctionResultContent)client.Requests[1].Single(static m => m.Role == ChatRole.Tool).Contents[0];
        var contents = (IList<AIContent>)result.Result!;
        Assert.Multiple(() =>
        {
            Assert.That(contents, Has.Count.EqualTo(2));
            Assert.That(contents[0], Is.InstanceOf<TextContent>());
            Assert.That(((TextContent)contents[0]).Text, Is.EqualTo("a screenshot"));
            Assert.That(contents[1], Is.InstanceOf<DataContent>());
            Assert.That(((DataContent)contents[1]).MediaType, Is.EqualTo("image/png"));
            Assert.That(((DataContent)contents[1]).Data.ToArray(), Is.EqualTo(s_imageBytes));
        });
    }

    [Test]
    public async Task Runtime_preserves_the_raw_string_result_of_a_plain_tool()
    {
        var client = new RecordingChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "echo"));
        client.EnqueueResponse(TextResponse("done"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(provider, client, new EchoTool());

        await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);

        var result = (FunctionResultContent)client.Requests[1].Single(static m => m.Role == ChatRole.Tool).Contents[0];
        Assert.That(result.Result, Is.EqualTo("echoed"));
    }

    [Test]
    public async Task Runtime_observes_a_text_summary_of_rich_content()
    {
        var observer = new RecordingToolObserver();
        var client = new RecordingChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "screenshot"));
        client.EnqueueResponse(TextResponse("done"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(provider, client, new ScreenshotTool(), observer);

        await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);

        Assert.That(observer.Results.Single().Result, Is.EqualTo("a screenshot"));
    }

    [Test]
    public async Task Runtime_summarizes_non_text_content_when_no_text_part_is_present()
    {
        var observer = new RecordingToolObserver();
        var client = new RecordingChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "image-only"));
        client.EnqueueResponse(TextResponse("done"));
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var session = await CreateSessionAsync(provider, client, new ImageOnlyTool(), observer);

        await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);

        Assert.That(observer.Results.Single().Result, Is.EqualTo("image:image/png"));
    }

    [Test]
    public async Task Middleware_uses_the_text_projection_of_a_content_tool()
    {
        var tool = new ScreenshotTool();
        var middleware = new FunctionCallingMiddleware();
        var turn = 0;

        await middleware.InvokeAsync(
            CreateTurnContext(tool),
            (_, _) => ValueTask.FromResult(turn++ == 0
                ? new AgentTurnResult(
                    [AgentMessage.FromText("assistant", """{ "type": "function_call", "name": "screenshot", "arguments": {} }""")],
                    new AgentTurnTelemetry(TimeSpan.Zero))
                : new AgentTurnResult(
                    [AgentMessage.FromText("assistant", "done")],
                    new AgentTurnTelemetry(TimeSpan.Zero))));

        Assert.That(tool.TextInvocations, Is.EqualTo(1));
    }

    [Test]
    public async Task McpToolAdapter_preserves_image_content_blocks()
    {
        await using var server = new InProcessMcpServer(CreateImageTool());
        var feature = new McpFeature(server.ClientTransport);
        var assembly = new AgentAssembly();
        await feature.ContributeAsync(assembly);

        var tool = assembly.Tools.Build().Single(static t => t.Name == "screenshot");
        Assert.That(tool, Is.InstanceOf<IContentTool>());

        var parts = await ((IContentTool)tool).InvokeContentAsync("{}");

        Assert.Multiple(() =>
        {
            Assert.That(parts, Has.Count.EqualTo(1));
            Assert.That(parts[0], Is.InstanceOf<ImageAgentContent>());
            var image = (ImageAgentContent)parts[0];
            Assert.That(image.MediaType, Is.EqualTo("image/png"));
            Assert.That(image.Data.ToArray(), Is.EqualTo(s_imageBytes));
        });
    }

    [Test]
    public async Task McpToolAdapter_text_projection_joins_text_blocks()
    {
        await using var server = new InProcessMcpServer(CreateTextTool());
        var feature = new McpFeature(server.ClientTransport);
        var assembly = new AgentAssembly();
        await feature.ContributeAsync(assembly);

        var tool = assembly.Tools.Build().Single(static t => t.Name == "notes");

        var text = await tool.InvokeAsync("{}");

        Assert.That(text, Is.EqualTo("first\nsecond"));
    }

    private static McpServerTool CreateImageTool()
        => McpServerTool.Create(
            (Func<RequestContext<CallToolRequestParams>, object>)ReturnImage,
            new McpServerToolCreateOptions { Name = "screenshot" });

    private static object ReturnImage(RequestContext<CallToolRequestParams> _) => new CallToolResult
    {
        Content = [ImageContentBlock.FromBytes(s_imageBytes, "image/png")],
    };

    private static McpServerTool CreateTextTool()
        => McpServerTool.Create(
            (Func<RequestContext<CallToolRequestParams>, object>)ReturnText,
            new McpServerToolCreateOptions { Name = "notes" });

    private static object ReturnText(RequestContext<CallToolRequestParams> _) => new CallToolResult
    {
        Content = [new TextContentBlock { Text = "first" }, new TextContentBlock { Text = "second" }],
    };

    private static AgentTurnContext CreateTurnContext(ITool tool)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ToolCatalog([tool]));
        return new AgentTurnContext(
            "content-session",
            [AgentMessage.FromText("user", "hi")],
            new AgentTurnServices(services.BuildServiceProvider()));
    }

    private static async Task<IAgentSession> CreateSessionAsync(
        IServiceProvider services,
        RecordingChatClient client,
        ITool tool,
        IToolCallObserver? observer = null)
    {
        var runtime = new ChatClientRuntime(client, Options.Create(new ChatClientRuntimeOptions()));
        return await new DefaultAgentSessionFactory(runtime, services).CreateSessionAsync(
            "content-session",
            new AgentDefinition("agent", [new StaticToolsFeature(tool, observer)]));
    }

    private static ChatResponse ToolCallResponse(string callId, string toolName)
        => new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, toolName, new Dictionary<string, object?>())]));

    private static ChatResponse TextResponse(string text)
        => new(new ChatMessage(ChatRole.Assistant, [new TextContent(text)]));

    private sealed class StaticToolsFeature(ITool tool, IToolCallObserver? observer) : IAgentFeature
    {
        public void Contribute(AgentAssembly assembly)
        {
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

    private sealed class ScreenshotTool : IContentTool
    {
        public int TextInvocations { get; private set; }

        public string Name => "screenshot";
        public string? Description => "Captures a screenshot.";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
        {
            TextInvocations++;
            return ValueTask.FromResult("a screenshot");
        }

        public ValueTask<IReadOnlyList<AgentContent>> InvokeContentAsync(
            string jsonArguments,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentContent>>(
                [new TextAgentContent("a screenshot"), new ImageAgentContent(s_imageBytes, "image/png")]);
    }

    private sealed class ImageOnlyTool : IContentTool
    {
        public string Name => "image-only";
        public string? Description => "Returns only an image.";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
            => ValueTask.FromResult("image:image/png");

        public ValueTask<IReadOnlyList<AgentContent>> InvokeContentAsync(
            string jsonArguments,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentContent>>([new ImageAgentContent(s_imageBytes, "image/png")]);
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

    private sealed class RecordingChatClient : IChatClient
    {
        private readonly Queue<ChatResponse> _responses = new();

        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public void EnqueueResponse(ChatResponse response) => _responses.Enqueue(response);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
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

    private sealed class InProcessMcpServer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly System.IO.Pipelines.Pipe _clientToServer = new();
        private readonly System.IO.Pipelines.Pipe _serverToClient = new();
        private readonly Task _running;

        public InProcessMcpServer(params McpServerTool[] tools)
        {
            var collection = new McpServerPrimitiveCollection<McpServerTool>();
            foreach (var tool in tools)
            {
                collection.Add(tool);
            }

            var options = new McpServerOptions
            {
                ServerInfo = new Implementation { Name = "in-process-content-server", Version = "1.0.0" },
                ToolCollection = collection,
            };

            _running = RunAsync(options);
        }

        public IClientTransport ClientTransport => new StreamClientTransport(
            _clientToServer.Writer.AsStream(),
            _serverToClient.Reader.AsStream());

        private async Task RunAsync(McpServerOptions options)
        {
            await using var server = McpServer.Create(
                new StreamServerTransport(_clientToServer.Reader.AsStream(), _serverToClient.Writer.AsStream()),
                options);
            await server.RunAsync(_stop.Token);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _clientToServer.Writer.Complete();
            _serverToClient.Writer.Complete();
            try
            {
                await _running;
            }
            catch (OperationCanceledException)
            {
                // Expected when the server is stopped.
            }
            _stop.Dispose();
        }
    }
}
