using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MyAgents.Core;
using MyAgents.Core.Tools;
using MyAgents.Mcp.Server;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class McpServerExposureTests
{
    [Test]
    public void CreateTools_preserves_name_description_and_input_schema()
    {
        var tools = AgentMcpServer.CreateTools([new SchemaTool()]);

        var protocolTool = tools.Single().ProtocolTool;
        Assert.Multiple(() =>
        {
            Assert.That(protocolTool.Name, Is.EqualTo("schema"));
            Assert.That(protocolTool.Description, Is.EqualTo("Has a schema."));
            Assert.That(protocolTool.InputSchema.GetProperty("type").GetString(), Is.EqualTo("object"));
            Assert.That(
                protocolTool.InputSchema.GetProperty("properties").GetProperty("city").GetProperty("type").GetString(),
                Is.EqualTo("string"));
        });
    }

    [Test]
    public void CreateTools_falls_back_to_an_empty_object_schema()
    {
        var tools = AgentMcpServer.CreateTools([new EchoTool()]);

        var schema = tools.Single().ProtocolTool.InputSchema;
        Assert.Multiple(() =>
        {
            Assert.That(schema.GetProperty("type").GetString(), Is.EqualTo("object"));
            Assert.That(schema.GetProperty("properties").EnumerateObject(), Is.Empty);
        });
    }

    [Test]
    public void CreateTools_rejects_duplicate_tool_names()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            AgentMcpServer.CreateTools([new EchoTool(), new EchoTool()]));

        Assert.That(error!.Message, Does.Contain("'echo'"));
    }

    [Test]
    public void CreateTools_exposes_the_wrapped_tool_as_metadata()
    {
        var tool = new EchoTool();

        var adapter = AgentMcpServer.CreateTools([tool]).Single();

        Assert.That(adapter.Metadata, Is.EquivalentTo(new object[] { tool }));
    }

    [Test]
    public void CreateOptions_publishes_the_server_identity_and_tools()
    {
        var options = AgentMcpServer.CreateOptions([new EchoTool()], "my-agents", version: "2.0.0", instructions: "be nice");

        Assert.Multiple(() =>
        {
            Assert.That(options.ServerInfo!.Name, Is.EqualTo("my-agents"));
            Assert.That(options.ServerInfo.Version, Is.EqualTo("2.0.0"));
            Assert.That(options.ServerInstructions, Is.EqualTo("be nice"));
            Assert.That(options.ToolCollection!.Select(static t => t.ProtocolTool.Name), Is.EqualTo(new[] { "echo" }));
        });
    }

    [Test]
    public void CreateOptions_defaults_the_version()
    {
        var options = AgentMcpServer.CreateOptions([new EchoTool()], "my-agents");

        Assert.That(options.ServerInfo!.Version, Is.EqualTo("1.0.0"));
    }

    [Test]
    public void CreateOptions_rejects_a_blank_server_name()
    {
        Assert.Throws<ArgumentException>(() => AgentMcpServer.CreateOptions([new EchoTool()], "  "));
    }

    [Test]
    public void CreateServer_rejects_a_null_transport()
    {
        Assert.Throws<ArgumentNullException>(() =>
            AgentMcpServer.CreateServer(null!, [new EchoTool()], "my-agents"));
    }

    [Test]
    public async Task InvokeAsync_serializes_arguments_and_returns_a_text_block()
    {
        var tool = new EchoTool();
        var adapter = AgentMcpServer.CreateTools([tool]).Single();

        var result = await adapter.InvokeAsync(CreateRequest(new Dictionary<string, JsonElement>
        {
            ["value"] = JsonSerializer.SerializeToElement("hello"),
        }));

        Assert.Multiple(() =>
        {
            Assert.That(result.IsError, Is.Not.True);
            Assert.That(((TextContentBlock)result.Content.Single()).Text, Is.EqualTo("echoed:hello"));
            Assert.That(tool.LastArguments, Is.EqualTo("""{"value":"hello"}"""));
        });
    }

    [Test]
    public async Task InvokeAsync_passes_an_empty_object_when_no_arguments_are_supplied()
    {
        var tool = new EchoTool();
        var adapter = AgentMcpServer.CreateTools([tool]).Single();

        await adapter.InvokeAsync(CreateRequest(arguments: null));

        Assert.That(tool.LastArguments, Is.EqualTo("{}"));
    }

    [Test]
    public async Task InvokeAsync_preserves_multi_modal_content_from_an_IContentTool()
    {
        var adapter = AgentMcpServer.CreateTools([new RichTool()]).Single();

        var result = await adapter.InvokeAsync(CreateRequest(arguments: null));

        Assert.Multiple(() =>
        {
            Assert.That(result.Content, Has.Count.EqualTo(3));
            Assert.That(((TextContentBlock)result.Content[0]).Text, Is.EqualTo("caption"));
            Assert.That(result.Content[1], Is.InstanceOf<ImageContentBlock>());
            Assert.That(((ImageContentBlock)result.Content[1]).MimeType, Is.EqualTo("image/png"));
            Assert.That(((ImageContentBlock)result.Content[1]).DecodedData.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(result.Content[2], Is.InstanceOf<EmbeddedResourceBlock>());
            Assert.That(
                ((BlobResourceContents)((EmbeddedResourceBlock)result.Content[2]).Resource).MimeType,
                Is.EqualTo("application/pdf"));
        });
    }

    [Test]
    public async Task InvokeAsync_maps_audio_and_uri_images_to_matching_blocks()
    {
        var adapter = AgentMcpServer.CreateTools([new AudioAndLinkTool()]).Single();

        var result = await adapter.InvokeAsync(CreateRequest(arguments: null));

        Assert.Multiple(() =>
        {
            Assert.That(result.Content[0], Is.InstanceOf<AudioContentBlock>());
            Assert.That(((AudioContentBlock)result.Content[0]).MimeType, Is.EqualTo("audio/wav"));
            Assert.That(result.Content[1], Is.InstanceOf<ResourceLinkBlock>());
            Assert.That(((ResourceLinkBlock)result.Content[1]).Name, Is.EqualTo("photo.png"));
        });
    }

    [Test]
    public async Task InvokeAsync_reports_tool_failures_as_an_error_result()
    {
        var adapter = AgentMcpServer.CreateTools([new FailingTool()]).Single();

        var result = await adapter.InvokeAsync(CreateRequest(arguments: null));

        Assert.Multiple(() =>
        {
            Assert.That(result.IsError, Is.True);
            Assert.That(((TextContentBlock)result.Content.Single()).Text, Is.EqualTo("tool exploded"));
        });
    }

    [Test]
    public void InvokeAsync_propagates_caller_cancellation()
    {
        var adapter = AgentMcpServer.CreateTools([new CancellingTool()]).Single();

        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await adapter.InvokeAsync(CreateRequest(arguments: null)));
    }

    private static RequestContext<CallToolRequestParams> CreateRequest(IDictionary<string, JsonElement>? arguments)
    {
        var transport = new StreamServerTransport(new MemoryStream(), new MemoryStream(), "test");
        var server = AgentMcpServer.CreateServer(transport, [], "test-server");

        return new RequestContext<CallToolRequestParams>(
            server,
            new JsonRpcRequest { Method = "tools/call" },
            new CallToolRequestParams { Name = "tool", Arguments = arguments });
    }

    private sealed class EchoTool : ITool
    {
        public string LastArguments { get; private set; } = string.Empty;

        public string Name => "echo";

        public string? Description => "Echoes the value argument.";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
        {
            LastArguments = jsonArguments;
            using var document = JsonDocument.Parse(jsonArguments);
            var value = document.RootElement.TryGetProperty("value", out var element) ? element.GetString() : null;
            return ValueTask.FromResult($"echoed:{value}");
        }
    }

    private sealed class SchemaTool : ITool
    {
        public string Name => "schema";

        public string? Description => "Has a schema.";

        public string? ParametersSchemaJson =>
            """{"type":"object","properties":{"city":{"type":"string"}},"required":["city"]}""";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
            => ValueTask.FromResult("ok");
    }

    private sealed class RichTool : IContentTool
    {
        public string Name => "rich";

        public string? Description => "Returns mixed content.";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
            => ValueTask.FromResult("rich");

        public ValueTask<IReadOnlyList<AgentContent>> InvokeContentAsync(
            string jsonArguments,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentContent>>(
            [
                new TextAgentContent("caption"),
                new ImageAgentContent(new byte[] { 1, 2, 3 }, "image/png"),
                new DocumentAgentContent(new byte[] { 4, 5 }, "application/pdf", "report.pdf"),
            ]);
    }

    private sealed class AudioAndLinkTool : IContentTool
    {
        public string Name => "audio";

        public string? Description => "Returns audio and a link.";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
            => ValueTask.FromResult("audio");

        public ValueTask<IReadOnlyList<AgentContent>> InvokeContentAsync(
            string jsonArguments,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentContent>>(
            [
                new AudioAgentContent(new byte[] { 9 }, "audio/wav"),
                new UriImageAgentContent(new Uri("https://example.test/images/photo.png"), "image/png"),
            ]);
    }

    private sealed class FailingTool : ITool
    {
        public string Name => "fail";

        public string? Description => "Always fails.";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("tool exploded");
    }

    private sealed class CancellingTool : ITool
    {
        public string Name => "cancel";

        public string? Description => "Always cancels.";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
            => throw new OperationCanceledException();
    }
}
