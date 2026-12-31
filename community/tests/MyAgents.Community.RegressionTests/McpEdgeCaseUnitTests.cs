using System.IO.Pipelines;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MyAgents.Core;
using MyAgents.Core.Tools;
using MyAgents.Mcp;
using MyAgents.Mcp.Server;

namespace MyAgents.Tests;

/// <summary>
/// Edge cases for publishing MyAgents tools over MCP (<see cref="AgentMcpServer"/>) and consuming them
/// (<see cref="McpFeature"/>, <see cref="McpMultiServerFeature"/>). Servers run in-process over stream pipes; the
/// protocol is real. Raw SDK clients are used where the wire result itself is under test.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class McpEdgeCaseUnitTests
{
    /// <summary>A tool that records its raw arguments and answers with a function of them.</summary>
    private const string DefaultSchema = """{"type":"object","properties":{"message":{"type":"string"}}}""";

    private sealed class RecordingTool(string name, Func<string, string> answer, string? schema = DefaultSchema, string? description = null) : ITool
    {

        public List<string> Received { get; } = [];

        public string Name => name;

        public string? Description => description;

        public string? ParametersSchemaJson => schema;

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
        {
            Received.Add(jsonArguments);
            return ValueTask.FromResult(answer(jsonArguments));
        }
    }

    private sealed class ThrowingTool(string name, Exception error) : ITool
    {
        public string Name => name;

        public string? Description => null;

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default) =>
            throw error;
    }

    /// <summary>A tool that returns several content parts, including an image.</summary>
    private sealed class PictureTool(byte[] png) : IContentTool
    {
        public string Name => "picture";

        public string? Description => null;

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult("caption only");

        public ValueTask<IReadOnlyList<AgentContent>> InvokeContentAsync(string jsonArguments, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<AgentContent>>(
                [new TextAgentContent("a red dot"), new ImageAgentContent(png, "image/png")]);
    }

    /// <summary>One MCP server over pipes. Each <see cref="Connect"/> call starts a new server session.</summary>
    private sealed class Server : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly List<(Pipe In, Pipe Out, Task Run)> _connections = [];
        private readonly Func<ITransport, McpServer> _create;

        public Server(Func<ITransport, McpServer> create) => _create = create;

        public static Server Publishing(string name, params ITool[] tools) =>
            new(transport => AgentMcpServer.CreateServer(transport, tools, name));

        public IClientTransport Connect()
        {
            var toServer = new Pipe();
            var toClient = new Pipe();
            var run = Task.Run(async () =>
            {
                await using var server = _create(new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()));
                await server.RunAsync(_stop.Token);
            });
            _connections.Add((toServer, toClient, run));
            return new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream());
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            foreach (var (input, output, run) in _connections)
            {
                input.Writer.Complete();
                output.Writer.Complete();
                try
                {
                    await run;
                }
                catch (OperationCanceledException)
                {
                    // Expected when the server is stopped.
                }
            }

            _stop.Dispose();
        }
    }

    private sealed class FailingTransport : IClientTransport
    {
        public string Name => "failing";

        public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default) =>
            throw new IOException("connection refused");
    }

    /// <summary>Records each connection it hands out, so disposal can be seen.</summary>
    private sealed class ObservedClientTransport(IClientTransport inner) : IClientTransport
    {
        public List<ObservedTransport> Connections { get; } = [];

        public string Name => inner.Name;

        public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var connection = new ObservedTransport(await inner.ConnectAsync(cancellationToken));
            Connections.Add(connection);
            return connection;
        }
    }

    private sealed class ObservedTransport(ITransport inner) : ITransport
    {
        public bool Disposed { get; private set; }

        public string? SessionId => inner.SessionId;

        public System.Threading.Channels.ChannelReader<JsonRpcMessage> MessageReader => inner.MessageReader;

        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default) =>
            inner.SendMessageAsync(message, cancellationToken);

        public async ValueTask DisposeAsync()
        {
            Disposed = true;
            await inner.DisposeAsync();
        }
    }

    private static async Task<AgentAssembly> ContributeAsync(IAgentFeature feature, CancellationToken ct)
    {
        var assembly = new AgentAssembly();
        switch (feature)
        {
            case McpFeature single:
                await single.ContributeAsync(assembly, ct);
                break;
            case McpMultiServerFeature multi:
                await multi.ContributeAsync(assembly, ct);
                break;
            default:
                feature.Contribute(assembly);
                break;
        }

        return assembly;
    }

    private static string TextOf(CallToolResult result) =>
        string.Join("", result.Content.OfType<TextContentBlock>().Select(t => t.Text));

    // ---------------------------------------------------------------- AgentMcpServer: construction

    [Test]
    public void CreateTools_DuplicateNames_AreRejected_IgnoringCase()
    {
        var tools = new ITool[] { new RecordingTool("echo", a => a), new RecordingTool("ECHO", a => a) };

        Assert.Throws<InvalidOperationException>(() => AgentMcpServer.CreateTools(tools));
    }

    [Test]
    public void CreateTools_KeepsRegistrationOrder()
    {
        var tools = AgentMcpServer.CreateTools([new RecordingTool("b", a => a), new RecordingTool("a", a => a), new RecordingTool("c", a => a)]);

        Assert.That(tools.Select(t => t.ProtocolTool.Name), Is.EqualTo(new[] { "b", "a", "c" }));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void CreateOptions_BlankServerName_IsRejected(string? name)
    {
        Assert.Catch<ArgumentException>(() => AgentMcpServer.CreateOptions([], name!));
    }

    [Test]
    public void CreateServer_NullTransport_IsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => AgentMcpServer.CreateServer(null!, [], "s"));
    }

    [Test]
    public void ServerToolAdapter_MalformedSchema_FailsAtConstruction()
    {
        var tool = new RecordingTool("bad", a => a, schema: "{not json");

        Assert.Catch<JsonException>(() => _ = new McpServerToolAdapter(tool));
    }

    // ---------------------------------------------------------------- AgentMcpServer: over the wire

    [Test]
    public async Task Initialize_ReportsTheServerNameVersionAndInstructions()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var withVersion = new Server(t => AgentMcpServer.CreateServer(t, [], "inventory", "4.2.0", "Use the lookup tool."));
        await using var defaulted = Server.Publishing("plain");

        await using var first = await McpClient.CreateAsync(withVersion.Connect(), cancellationToken: ct);
        await using var second = await McpClient.CreateAsync(defaulted.Connect(), cancellationToken: ct);

        Assert.That(first.ServerInfo.Name, Is.EqualTo("inventory"));
        Assert.That(first.ServerInfo.Version, Is.EqualTo("4.2.0"));
        Assert.That(first.ServerInstructions, Is.EqualTo("Use the lookup tool."));
        Assert.That(second.ServerInfo.Version, Is.EqualTo("1.0.0"), "The documented default version was not used.");
    }

    [Test]
    public async Task ListTools_PreservesDescriptionAndSchema_AndANullSchemaBecomesAnEmptyObject()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        const string Schema = """{"type":"object","properties":{"sku":{"type":"string","description":"Stock unit."}},"required":["sku"]}""";
        await using var server = Server.Publishing(
            "s",
            new RecordingTool("lookup", a => a, Schema, "Looks up stock."),
            new RecordingTool("ping", a => a, schema: null));
        await using var client = await McpClient.CreateAsync(server.Connect(), cancellationToken: ct);

        var tools = await client.ListToolsAsync(cancellationToken: ct);

        var lookup = tools.Single(t => t.Name == "lookup");
        var ping = tools.Single(t => t.Name == "ping");
        Assert.That(lookup.Description, Is.EqualTo("Looks up stock."));
        Assert.That(JsonElement.DeepEquals(lookup.JsonSchema, JsonDocument.Parse(Schema).RootElement), Is.True,
            $"Schema changed on the wire: {lookup.JsonSchema.GetRawText()}");
        Assert.That(ping.JsonSchema.GetProperty("type").GetString(), Is.EqualTo("object"));
        Assert.That(ping.JsonSchema.GetProperty("properties").EnumerateObject(), Is.Empty);
    }

    [Test]
    public async Task CallTool_WithNoArguments_PassesAnEmptyObjectToTheTool()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = new RecordingTool("ping", _ => "pong");
        await using var server = Server.Publishing("s", tool);
        await using var client = await McpClient.CreateAsync(server.Connect(), cancellationToken: ct);

        var result = await client.CallToolAsync("ping", cancellationToken: ct);

        Assert.That(TextOf(result), Is.EqualTo("pong"));
        Assert.That(tool.Received, Is.EqualTo(new[] { "{}" }));
    }

    [Test]
    public async Task CallTool_NestedArguments_ReachTheToolIntact()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = new RecordingTool("order", _ => "ok");
        await using var server = Server.Publishing("s", tool);
        await using var client = await McpClient.CreateAsync(server.Connect(), cancellationToken: ct);
        var args = new Dictionary<string, object?>
        {
            ["qty"] = 3,
            ["price"] = 19.99,
            ["gift"] = true,
            ["tags"] = new[] { "a", "b" },
            ["ship"] = new Dictionary<string, object?> { ["city"] = "Zürich", ["zip"] = null },
        };

        await client.CallToolAsync("order", args, cancellationToken: ct);

        using var received = JsonDocument.Parse(tool.Received.Single());
        var root = received.RootElement;
        Assert.That(root.GetProperty("qty").GetInt32(), Is.EqualTo(3));
        Assert.That(root.GetProperty("price").GetDouble(), Is.EqualTo(19.99));
        Assert.That(root.GetProperty("gift").GetBoolean(), Is.True);
        Assert.That(root.GetProperty("tags").EnumerateArray().Select(e => e.GetString()), Is.EqualTo(new[] { "a", "b" }));
        Assert.That(root.GetProperty("ship").GetProperty("city").GetString(), Is.EqualTo("Zürich"));
        Assert.That(root.GetProperty("ship").GetProperty("zip").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task CallTool_AToolThatThrows_ReturnsAnErrorResult_WithTheMessage_AndTheServerStaysUp()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = Server.Publishing(
            "s",
            new ThrowingTool("explode", new InvalidOperationException("disk on fire")),
            new RecordingTool("ping", _ => "pong"));
        await using var client = await McpClient.CreateAsync(server.Connect(), cancellationToken: ct);

        var failed = await client.CallToolAsync("explode", cancellationToken: ct);
        var after = await client.CallToolAsync("ping", cancellationToken: ct);

        Assert.That(failed.IsError, Is.True);
        Assert.That(TextOf(failed), Is.EqualTo("disk on fire"));
        Assert.That(TextOf(after), Is.EqualTo("pong"), "The server stopped answering after a tool failed.");
    }

    [Test]
    public async Task CallTool_ContentTool_KeepsTextAndImageParts()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        await using var server = Server.Publishing("s", new PictureTool(png));
        await using var client = await McpClient.CreateAsync(server.Connect(), cancellationToken: ct);

        var result = await client.CallToolAsync("picture", cancellationToken: ct);

        Assert.That(result.Content, Has.Count.EqualTo(2));
        Assert.That(((TextContentBlock)result.Content[0]).Text, Is.EqualTo("a red dot"));
        var image = (ImageContentBlock)result.Content[1];
        Assert.That(image.MimeType, Is.EqualTo("image/png"));
        Assert.That(image.DecodedData.ToArray(), Is.EqualTo(png));
    }

    // ---------------------------------------------------------------- McpFeature: client side

    [Test]
    public void McpFeature_NullTransport_IsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => _ = new McpFeature(null!));
    }

    [Test]
    public async Task McpFeature_ImportedTool_KeepsTheServerSchemaAndDescription()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        const string Schema = """{"type":"object","properties":{"n":{"type":"integer"}},"required":["n"]}""";
        await using var server = Server.Publishing("s", new RecordingTool("square", a => a, Schema, "Squares n."));

        var assembly = await ContributeAsync(new McpFeature(server.Connect()), ct);
        var tool = assembly.Tools.Build().Single(t => t.Name == "square");

        Assert.That(tool.Description, Is.EqualTo("Squares n."));
        Assert.That(JsonElement.DeepEquals(JsonDocument.Parse(tool.ParametersSchemaJson!).RootElement, JsonDocument.Parse(Schema).RootElement), Is.True);
    }

    [Test]
    public async Task McpFeature_ImportedTool_ReturnsImagesAsImageContent()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 9 };
        await using var server = Server.Publishing("s", new PictureTool(png));

        var assembly = await ContributeAsync(new McpFeature(server.Connect()), ct);
        var tool = (IContentTool)assembly.Tools.Build().Single(t => t.Name == "picture");
        var parts = await tool.InvokeContentAsync("{}", ct);

        Assert.That(parts, Has.Count.EqualTo(2));
        Assert.That(((TextAgentContent)parts[0]).Text, Is.EqualTo("a red dot"));
        var image = (ImageAgentContent)parts[1];
        Assert.That(image.MediaType, Is.EqualTo("image/png"));
        Assert.That(image.Data.ToArray(), Is.EqualTo(png));
    }

    [Test]
    public async Task McpFeature_ServerToolError_IsReturnedAsAnErrorPayload_NotThrown()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = Server.Publishing("s", new ThrowingTool("explode", new InvalidOperationException("disk on fire")));

        var assembly = await ContributeAsync(new McpFeature(server.Connect()), ct);
        var text = await assembly.Tools.Build().Single().InvokeAsync("{}", ct);

        TestContext.Out.WriteLine(text);
        using var doc = JsonDocument.Parse(text);
        Assert.That(doc.RootElement.GetProperty("error").GetBoolean(), Is.True);
        Assert.That(text, Does.Contain("disk on fire"));
    }

    [TestCase("")]
    [TestCase("   ")]
    public async Task McpFeature_BlankArguments_CallTheToolWithAnEmptyObject(string arguments)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var serverTool = new RecordingTool("ping", _ => "pong");
        await using var server = Server.Publishing("s", serverTool);

        var assembly = await ContributeAsync(new McpFeature(server.Connect()), ct);
        var answer = await assembly.Tools.Build().Single().InvokeAsync(arguments, ct);

        Assert.That(answer, Is.EqualTo("pong"));
        Assert.That(serverTool.Received, Is.EqualTo(new[] { "{}" }));
    }

    [Test]
    public async Task McpFeature_AllowListNamingNoServerTool_OffersNoServerTools()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = Server.Publishing("s", new RecordingTool("echo", a => a));

        var assembly = await ContributeAsync(
            new McpFeature(server.Connect(), new McpFeatureOptions(AllowedToolNames: new HashSet<string> { "missing" })),
            ct);

        Assert.That(assembly.Tools.Build(), Is.Empty);
    }

    [Test]
    public async Task McpFeature_EmptyAllowList_OffersEveryTool()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = Server.Publishing("s", new RecordingTool("a", x => x), new RecordingTool("b", x => x));

        var assembly = await ContributeAsync(
            new McpFeature(server.Connect(), new McpFeatureOptions(AllowedToolNames: new HashSet<string>())),
            ct);

        Assert.That(assembly.Tools.Build().Select(t => t.Name), Is.EquivalentTo(new[] { "a", "b" }));
    }

    [Test]
    public async Task McpFeature_ServerThatCannotBeReached_FailsTheContribution()
    {
        var ct = TestContext.CurrentContext.CancellationToken;

        await Assert.CatchAsync(async () => await ContributeAsync(new McpFeature(new FailingTransport()), ct));
    }

    // ---------------------------------------------------------------- McpMultiServerFeature

    [Test]
    public void MultiServer_NoServers_IsRejected()
    {
        Assert.Throws<ArgumentException>(() => _ = new McpMultiServerFeature([]));
        Assert.Throws<ArgumentNullException>(() => _ = new McpMultiServerFeature(null!));
    }

    [Test]
    public async Task MultiServer_AllowListMatchesTheBareToolName_OnEveryServer()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var alpha = Server.Publishing("alpha", new RecordingTool("search", x => x), new RecordingTool("admin", x => x));
        await using var beta = Server.Publishing("beta", new RecordingTool("search", x => x));
        var feature = new McpMultiServerFeature(
            [new("alpha", alpha.Connect()), new("beta", beta.Connect())],
            new McpMultiServerFeatureOptions(AllowedToolNames: new HashSet<string> { "search" }));

        var assembly = await ContributeAsync(feature, ct);

        Assert.That(assembly.Tools.Build().Select(t => t.Name), Is.EquivalentTo(new[] { "alpha_search", "beta_search" }));
    }

    [Test]
    public async Task MultiServer_SameToolNameOnTwoServers_EachPrefixedToolCallsItsOwnServer()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var alphaTool = new RecordingTool("search", _ => "from alpha");
        var betaTool = new RecordingTool("search", _ => "from beta");
        await using var alpha = Server.Publishing("alpha", alphaTool);
        await using var beta = Server.Publishing("beta", betaTool);
        var feature = new McpMultiServerFeature([new("alpha", alpha.Connect()), new("beta", beta.Connect())]);

        var assembly = await ContributeAsync(feature, ct);
        var tools = assembly.Tools.Build();
        var betaAnswer = await tools.Single(t => t.Name == "beta_search").InvokeAsync("{\"message\":\"q\"}", ct);

        Assert.That(betaAnswer, Is.EqualTo("from beta"));
        Assert.That(betaTool.Received, Has.Count.EqualTo(1));
        Assert.That(alphaTool.Received, Is.Empty, "A prefixed tool was routed to the wrong server.");
    }

    [Test]
    public async Task MultiServer_DisposingTheSession_ClosesEveryConnection()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var alpha = Server.Publishing("alpha", new RecordingTool("a", x => x));
        await using var beta = Server.Publishing("beta", new RecordingTool("b", x => x));
        var alphaTransport = new ObservedClientTransport(alpha.Connect());
        var betaTransport = new ObservedClientTransport(beta.Connect());
        var session = AgentTestKit.CreateSession(
            new ScriptedChatClient(_ => "ok"),
            "mcp-multi-dispose",
            [new McpMultiServerFeature([new("alpha", alphaTransport), new("beta", betaTransport)])]);
        await session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct);

        await ((IAsyncDisposable)session).DisposeAsync();

        Assert.That(alphaTransport.Connections.Single().Disposed, Is.True);
        Assert.That(betaTransport.Connections.Single().Disposed, Is.True);
    }

    [Test]
    public async Task MultiServer_WhenALaterServerFailsToConnect_TheEarlierConnectionIsClosed()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var alpha = Server.Publishing("alpha", new RecordingTool("a", x => x));
        var alphaTransport = new ObservedClientTransport(alpha.Connect());

        // Session creation runs the feature, so the failure surfaces here and no session is returned to dispose.
        var error = Assert.Catch(() => AgentTestKit.CreateSession(
            new ScriptedChatClient(_ => "ok"),
            "mcp-multi-partial",
            [new McpMultiServerFeature([new("alpha", alphaTransport), new("down", new FailingTransport())])]));
        TestContext.Out.WriteLine($"Creation failed with: {error?.GetType().Name}: {error?.Message}");
        await Task.Delay(100, ct);

        Assert.That(alphaTransport.Connections, Has.Count.EqualTo(1), "Precondition failed: alpha was never connected.");
        Assert.That(alphaTransport.Connections[0].Disposed, Is.True,
            "The first server's connection stayed open after the feature failed on the second server.");
    }
}
