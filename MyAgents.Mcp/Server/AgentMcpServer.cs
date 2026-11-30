using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MyAgents.Core;
using MyAgents.Core.Tools;

namespace MyAgents.Mcp.Server;

/// <summary>
/// Exposes a MyAgents tool catalog as an MCP server, so any MCP client can call the same tools an
/// agent uses.
/// </summary>
/// <remarks>
/// <para>
/// This is the inverse of <see cref="McpFeature"/>: instead of importing remote MCP tools into an
/// agent, it publishes an agent's <see cref="ITool"/> instances over MCP. Tool names, descriptions,
/// and JSON input schemas are preserved, and <see cref="IContentTool"/> results keep their
/// multi-modal parts.
/// </para>
/// <para>
/// <see cref="RunStdioAsync"/> hosts the server over stdio. For HTTP hosting, create a
/// <c>StreamableHttpServerTransport</c> and pass it to <see cref="CreateServer"/>, or use the
/// <c>ModelContextProtocol.AspNetCore</c> package to map the server onto an ASP.NET Core endpoint.
/// </para>
/// </remarks>
public static class AgentMcpServer
{
    private const string DefaultVersion = "1.0.0";

    /// <summary>
    /// Wraps each tool in the catalog as an MCP server tool.
    /// </summary>
    /// <param name="tools">The tools to expose. Duplicate names are rejected.</param>
    /// <returns>The MCP server tools, in registration order.</returns>
    public static IReadOnlyList<McpServerTool> CreateTools(IEnumerable<ITool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);

        var catalog = new ToolCatalog(tools);
        var serverTools = new List<McpServerTool>(catalog.Tools.Count);
        foreach (var tool in catalog.Tools)
        {
            serverTools.Add(new McpServerToolAdapter(tool));
        }

        return serverTools.AsReadOnly();
    }

    /// <summary>
    /// Builds <see cref="McpServerOptions"/> that publish the supplied tools.
    /// </summary>
    /// <param name="tools">The tools to expose.</param>
    /// <param name="name">The server name reported to clients.</param>
    /// <param name="version">The server version reported to clients. Defaults to <c>1.0.0</c>.</param>
    /// <param name="instructions">Optional server instructions returned during initialization.</param>
    public static McpServerOptions CreateOptions(
        IEnumerable<ITool> tools,
        string name,
        string? version = null,
        string? instructions = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var options = new McpServerOptions
        {
            ServerInfo = new Implementation
            {
                Name = name,
                Version = version ?? DefaultVersion,
            },
            ServerInstructions = instructions,
            ToolCollection = new McpServerPrimitiveCollection<McpServerTool>(StringComparer.Ordinal),
        };

        foreach (var tool in CreateTools(tools))
        {
            options.ToolCollection.Add(tool);
        }

        return options;
    }

    /// <summary>
    /// Creates an <see cref="McpServer"/> that publishes the supplied tools over
    /// <paramref name="transport"/>.
    /// </summary>
    /// <param name="transport">The transport to serve on.</param>
    /// <param name="tools">The tools to expose.</param>
    /// <param name="name">The server name reported to clients.</param>
    /// <param name="version">The server version reported to clients.</param>
    /// <param name="instructions">Optional server instructions returned during initialization.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    /// <param name="serviceProvider">Optional service provider made available to tool invocations.</param>
    public static McpServer CreateServer(
        ITransport transport,
        IEnumerable<ITool> tools,
        string name,
        string? version = null,
        string? instructions = null,
        ILoggerFactory? loggerFactory = null,
        IServiceProvider? serviceProvider = null)
    {
        ArgumentNullException.ThrowIfNull(transport);

        return McpServer.Create(
            transport,
            CreateOptions(tools, name, version, instructions),
            loggerFactory,
            serviceProvider);
    }

    /// <summary>
    /// Runs an MCP server over stdio until <paramref name="cancellationToken"/> is cancelled or the
    /// client disconnects.
    /// </summary>
    /// <param name="tools">The tools to expose.</param>
    /// <param name="name">The server name reported to clients.</param>
    /// <param name="version">The server version reported to clients.</param>
    /// <param name="instructions">Optional server instructions returned during initialization.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    /// <param name="serviceProvider">Optional service provider made available to tool invocations.</param>
    /// <param name="cancellationToken">Cancels the server loop.</param>
    public static async Task RunStdioAsync(
        IEnumerable<ITool> tools,
        string name,
        string? version = null,
        string? instructions = null,
        ILoggerFactory? loggerFactory = null,
        IServiceProvider? serviceProvider = null,
        CancellationToken cancellationToken = default)
    {
        await using var transport = new StdioServerTransport(name, loggerFactory);
        await using var server = CreateServer(
            transport,
            tools,
            name,
            version,
            instructions,
            loggerFactory,
            serviceProvider);

        await server.RunAsync(cancellationToken).ConfigureAwait(false);
    }
}
