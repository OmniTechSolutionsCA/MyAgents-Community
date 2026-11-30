using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using MyAgents.Core;
using MyAgents.Core.Tools;

namespace MyAgents.Mcp;

/// <summary>
/// Adapts a single <see cref="McpClientTool"/> as an <see cref="IContentTool"/>.
/// Preserves the MCP tool name and description so the LLM runtime gets
/// accurate metadata for function-calling decisions, and preserves non-text
/// MCP content blocks (images, audio, embedded resources) instead of flattening them.
/// </summary>
internal sealed class McpToolAdapter : IContentTool
{
    private readonly McpClient _client;
    private readonly McpClientTool _mcpTool;
    private readonly string _prefix;

    public string Name => string.IsNullOrEmpty(_prefix) ? _mcpTool.Name : $"{_prefix}_{_mcpTool.Name}";
    public string? Description => _mcpTool.Description;
    public string? ParametersSchemaJson => _mcpTool.JsonSchema.GetRawText();

    public McpToolAdapter(McpClient client, McpClientTool mcpTool, string? prefix = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _mcpTool = mcpTool ?? throw new ArgumentNullException(nameof(mcpTool));
        _prefix = prefix ?? string.Empty;
    }

    public async ValueTask<string> InvokeAsync(
        string jsonArguments,
        CancellationToken cancellationToken = default)
    {
        var parts = await InvokeContentAsync(jsonArguments, cancellationToken).ConfigureAwait(false);
        var text = string.Join("\n", parts.OfType<TextAgentContent>().Select(static part => part.Text));
        return text.Length > 0 ? text : JsonSerializer.Serialize(parts);
    }

    public async ValueTask<IReadOnlyList<AgentContent>> InvokeContentAsync(
        string jsonArguments,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyDictionary<string, object?>? args = null;
        if (!string.IsNullOrWhiteSpace(jsonArguments))
        {
            args = JsonSerializer.Deserialize<Dictionary<string, object?>>(jsonArguments);
        }

        CallToolResult result = await _client.CallToolAsync(
            _mcpTool.Name,
            args,
            progress: null,
            options: null,
            cancellationToken);

        if (result.IsError == true)
        {
            return [new TextAgentContent(JsonSerializer.Serialize(new { error = true, content = result.Content }))];
        }

        var parts = new List<AgentContent>(result.Content.Count);
        foreach (var block in result.Content)
        {
            parts.Add(MapBlock(block));
        }

        return parts;
    }

    private static AgentContent MapBlock(ContentBlock block) => block switch
    {
        TextContentBlock text => new TextAgentContent(text.Text),
        ImageContentBlock image => new ImageAgentContent(image.DecodedData, image.MimeType ?? DefaultMediaType),
        AudioContentBlock audio => new AudioAgentContent(audio.DecodedData, audio.MimeType ?? DefaultMediaType),
        EmbeddedResourceBlock { Resource: TextResourceContents textResource } => new TextAgentContent(textResource.Text),
        EmbeddedResourceBlock { Resource: BlobResourceContents blob } =>
            new DataAgentContent(blob.DecodedData, blob.MimeType ?? DefaultMediaType),
        ResourceLinkBlock link => new TextAgentContent($"[resource] {link.Name} <{link.Uri}>"),
        _ => new TextAgentContent(JsonSerializer.Serialize(block)),
    };

    private const string DefaultMediaType = "application/octet-stream";
}
