using System.IO.Pipelines;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MyAgents.Core;
using MyAgents.Core.Tools;
using MyAgents.Mcp;
using MyAgents.Mcp.Server;

namespace MyAgents.Tests;

/// <summary>
/// MCP client features against a real MCP server running in the same process, over stream pipes. The protocol
/// is real; no network or child process is involved. The model is scripted.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class McpLoopbackUnitTests
{
    /// <summary>A tool the server publishes. It records each call's raw arguments and returns a fixed answer.</summary>
    private sealed class ServerTool(string name, string answer) : ITool
    {
        public List<string> ReceivedArguments { get; } = [];

        public string Name => name;

        public string? Description => $"Server tool {name}.";

        public string? ParametersSchemaJson => """
            {
              "type": "object",
              "properties": { "message": { "type": "string" } },
              "required": ["message"]
            }
            """;

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
        {
            ReceivedArguments.Add(jsonArguments);
            return ValueTask.FromResult(answer);
        }
    }

    /// <summary>
    /// An MCP server publishing the given tools, served over in-memory pipes. Disposing it stops the server loop.
    /// </summary>
    private sealed class LoopbackMcpServer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Pipe _clientToServer = new();
        private readonly Pipe _serverToClient = new();
        private readonly Task _running;

        public LoopbackMcpServer(string name, params ITool[] tools)
        {
            _running = RunAsync(name, tools);
        }

        /// <summary>The client end of the pipe pair. Pass to <see cref="McpFeature"/>.</summary>
        public IClientTransport ClientTransport => new StreamClientTransport(
            _clientToServer.Writer.AsStream(),
            _serverToClient.Reader.AsStream());

        /// <summary>Completes when the server loop has ended.</summary>
        public Task Running => _running;

        private async Task RunAsync(string name, IEnumerable<ITool> tools)
        {
            await using var server = AgentMcpServer.CreateServer(
                new StreamServerTransport(_clientToServer.Reader.AsStream(), _serverToClient.Writer.AsStream()),
                tools,
                name);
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

    [Test]
    public async Task McpFeature_OffersEveryToolTheServerPublishes()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new LoopbackMcpServer("loopback", new ServerTool("echo", "echoed"), new ServerTool("secret-tool", "hidden"));
        var client = new RequestRecordingChatClient(new ScriptedChatClient(_ => "ok"));
        var session = AgentTestKit.CreateSession(client, "mcp-all", [new McpFeature(server.ClientTransport)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct);

        var offered = client.ToolNamesPerCall.Single();
        TestContext.Out.WriteLine($"Tools offered: {string.Join(", ", offered)}");
        Assert.That(offered, Does.Contain("echo"));
        Assert.That(offered, Does.Contain("secret-tool"));
    }

    [Test]
    public async Task McpFeature_AllowList_OffersOnlyTheNamedTools()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new LoopbackMcpServer("loopback", new ServerTool("echo", "echoed"), new ServerTool("secret-tool", "hidden"));
        var client = new RequestRecordingChatClient(new ScriptedChatClient(_ => "ok"));
        var feature = new McpFeature(
            server.ClientTransport,
            new McpFeatureOptions(AllowedToolNames: new HashSet<string> { "echo" }));
        var session = AgentTestKit.CreateSession(client, "mcp-allow", [feature]);

        await session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct);

        var offered = client.ToolNamesPerCall.Single();
        Assert.That(offered, Does.Contain("echo"));
        Assert.That(offered, Does.Not.Contain("secret-tool"), "The allow-list did not hide a tool.");
    }

    [Test]
    public async Task ModelToolCall_ReachesTheServer_AndItsResultReturnsToTheModel()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var serverTool = new ServerTool("echo", "server-echo: hi");
        await using var server = new LoopbackMcpServer("loopback", serverTool);
        var model = new ScriptedToolCallClient(messages =>
        {
            var results = ScriptedToolCallClient.ToolResultTexts(messages);
            return results.Any(r => r.Contains("server-echo: hi"))
                ? ScriptedToolCallClient.Text("The server said: server-echo: hi")
                : ScriptedToolCallClient.ToolCall("m-1", "echo", new Dictionary<string, object?> { ["message"] = "hi" });
        });
        var session = AgentTestKit.CreateSession(model, "mcp-roundtrip", [new McpFeature(server.ClientTransport)]);

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("Echo hi through the server."), ct);

        Assert.That(model.Calls, Is.EqualTo(2), "Expected a tool request and then a final answer.");
        Assert.That(serverTool.ReceivedArguments, Has.Count.EqualTo(1), "The server-side tool was not called exactly once.");
        using (var args = JsonDocument.Parse(serverTool.ReceivedArguments[0]))
        {
            Assert.That(args.RootElement.GetProperty("message").GetString(), Is.EqualTo("hi"),
                "The arguments did not cross the wire intact.");
        }

        Assert.That(ScriptedToolCallClient.ToolResultTexts(model.Requests[1]).Any(r => r.Contains("server-echo: hi")), Is.True,
            "The server's result did not reach the model.");
        Assert.That(AgentTestKit.AssistantText(result), Does.Contain("server-echo: hi"));
    }

    [Test]
    public async Task MultiServer_OffersTheToolsFromEveryConfiguredServer()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var alpha = new LoopbackMcpServer("alpha", new ServerTool("alpha-search", "alpha result"));
        await using var beta = new LoopbackMcpServer("beta", new ServerTool("beta-lookup", "beta result"));
        var client = new RequestRecordingChatClient(new ScriptedChatClient(_ => "ok"));
        var feature = new McpMultiServerFeature(
        [
            new McpMultiServerFeature.ServerConfig("alpha", alpha.ClientTransport),
            new McpMultiServerFeature.ServerConfig("beta", beta.ClientTransport),
        ]);
        var session = AgentTestKit.CreateSession(client, "mcp-multi", [feature]);

        await session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct);

        // McpMultiServerFeature names each tool "{server}_{tool}" (McpMultiServerFeature.cs), so the server's
        // name is a prefix and two servers cannot collide on a bare tool name.
        var offered = client.ToolNamesPerCall.Single();
        TestContext.Out.WriteLine($"Tools offered: {string.Join(", ", offered)}");
        Assert.That(offered, Does.Contain("alpha_alpha-search"));
        Assert.That(offered, Does.Contain("beta_beta-lookup"));
    }

    /// <summary>A client transport that hands out <see cref="ObservedTransport"/> connections, so disposal can be seen.</summary>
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

    /// <summary>Delegates to a real connection and records whether it was disposed.</summary>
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

    [Test]
    public async Task DisposingTheSession_DisposesTheMcpConnection()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new LoopbackMcpServer("loopback", new ServerTool("echo", "echoed"));
        var transport = new ObservedClientTransport(server.ClientTransport);
        var session = AgentTestKit.CreateSession(
            new ScriptedChatClient(_ => "ok"),
            "mcp-dispose",
            [new McpFeature(transport)]);
        await session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct);
        Assert.That(transport.Connections, Has.Count.EqualTo(1), "Precondition failed: no MCP connection was made.");
        Assert.That(transport.Connections[0].Disposed, Is.False, "Precondition failed: the connection closed early.");

        await ((IAsyncDisposable)session).DisposeAsync();

        Assert.That(transport.Connections[0].Disposed, Is.True,
            "The MCP connection was still open after the agent session was disposed.");
    }
}
