# Model Context Protocol (MCP) Integration

The `MyAgents.Mcp` package provides first-class integration with the [Model Context Protocol (MCP)](https://modelcontextprotocol.io), allowing your agents to discover and invoke external tools, import server prompts, read external resources, hot-reload MCP connections at runtime, discover local skill packs, and — in the other direction — publish an agent's own tools as an MCP server.

## Installation

```bash
dotnet add package MyAgents.Mcp
```

## How MCP Works with MyAgents

When you register `McpFeature` or `McpMultiServerFeature` on an `AgentDefinition`, the feature connects to the configured MCP transport(s) during `CreateSessionAsync`, imports tools as `ITool` adapters, and optionally registers MCP prompts and resource-reading tools:

```mermaid
flowchart LR
    Session["IAgentSession"] --> Feature["McpFeature / McpMultiServerFeature"]
    Feature --> Context["IMcpSessionContext"]
    Feature --> HotReload["McpServerHotReloadManager & DynamicToolCatalog"]
    Context -->|Stdio or HTTP/SSE| Server["External MCP Server(s)"]
    Server --> Tools["MCP Tools, Prompts & Resources"]
```

---

## 1. Single MCP Server (`McpFeature`)

### Local Process MCP Server (Stdio)

```csharp
using ModelContextProtocol.Client;
using MyAgents.Core;
using MyAgents.Mcp;

var transport = new StdioClientTransport(new StdioClientTransportOptions
{
    Command = "npx",
    Arguments = ["-y", "@modelcontextprotocol/server-sqlite", "--db-path", "analytics.db"]
});

var mcpFeature = new McpFeature(
    transport,
    new McpFeatureOptions(ImportPrompts: true, ExposeResourceTools: true));

var definition = new AgentDefinition("data-agent", [mcpFeature]);

// Use CreateSessionAsync when features perform async I/O during assembly
var factory = (DefaultAgentSessionFactory)serviceProvider.GetRequiredService<IAgentSessionFactory>();
await using var session = await factory.CreateSessionAsync("mcp-session-1", definition, cancellationToken);
```

### Remote MCP Server (HTTP / SSE)

```csharp
using ModelContextProtocol.Client;
using MyAgents.Mcp;

var httpTransport = new HttpClientTransport(new HttpClientTransportOptions
{
    Endpoint = new Uri("https://mcp.internal.corp/sse")
});

var mcpFeature = new McpFeature(httpTransport);
```

---

## 2. Multi-Server Aggregation (`McpMultiServerFeature`)

When an agent needs tools from multiple MCP servers simultaneously, use `McpMultiServerFeature` with `McpMultiServerFeature.ServerConfig`:

```csharp
using ModelContextProtocol.Client;
using MyAgents.Core;
using MyAgents.Mcp;

var servers = new[]
{
    new McpMultiServerFeature.ServerConfig(
        Name: "db",
        Transport: new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = "npx",
            Arguments = ["-y", "@modelcontextprotocol/server-sqlite", "app.db"]
        }),
        EnableDynamicRefresh: true),

    new McpMultiServerFeature.ServerConfig(
        Name: "filesystem",
        Transport: new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = "npx",
            Arguments = ["-y", "@modelcontextprotocol/server-filesystem", "/workspace"]
        }),
        EnableDynamicRefresh: true)
};

var options = new McpMultiServerFeatureOptions(
    ImportPrompts: true,
    ExposeResourceTools: true,
    AllowedToolNames: null); // Or pass a HashSet<string> to allowlist specific tools

var multiServerFeature = new McpMultiServerFeature(
    servers: servers,
    options: options,
    refreshInterval: TimeSpan.FromMinutes(5));

multiServerFeature.ToolListChanged += (_, args) =>
{
    Console.WriteLine($"MCP server '{args.ServerName}' updated its tool list ({args.Tools.Count} tools).");
};

var definition = new AgentDefinition("poly-agent", [multiServerFeature]);
```

---

## 3. Dynamic Hot-Reload & Skill Discovery (`McpHotReloadFeature`)

For long-running sessions where MCP servers are added, removed, or reloaded on the fly, use `DynamicToolCatalog`, `McpServerHotReloadManager`, and `McpHotReloadFeature`:

```csharp
using MyAgents.Core;
using MyAgents.Mcp;

var catalog = new DynamicToolCatalog();
await using var hotReloadManager = new McpServerHotReloadManager(catalog);
var skillDiscovery = new McpSkillDiscoveryService();

// Register an MCP server dynamically at runtime
await hotReloadManager.RegisterServerAsync("github", githubTransport, cancellationToken);

// Trigger a hot-reload of a specific server or all servers
McpServerReloadResult reloadResult = await hotReloadManager.ReloadServerAsync("github", cancellationToken);
Console.WriteLine($"Reloaded {reloadResult.ServerName}: {reloadResult.NewToolCount} tools active.");

// Equip the agent with hot-reload and skill discovery tools:
// - list_active_mcp_servers
// - reload_mcp_servers
// - discover_skills
var definition = new AgentDefinition("dynamic-agent", [
    new McpHotReloadFeature(hotReloadManager, catalog, skillDiscovery)
]);
```

### Discovering Local Skill Manifests (`ISkillDiscoveryService`)

`McpSkillDiscoveryService` scans a directory for skill manifests (`SKILL.md` or JSON skill definitions) and returns structured `DiscoveredSkill` metadata (`Name`, `Description`, `SourcePath`, `Tags`):

```csharp
IReadOnlyList<DiscoveredSkill> skills = await skillDiscovery.DiscoverSkillsAsync(
    directoryPath: ".agents/skills",
    cancellationToken: cancellationToken);

foreach (var skill in skills)
{
    Console.WriteLine($"Skill: {skill.Name} - {skill.Description} ({string.Join(", ", skill.Tags)})");
}
```

---

## 4. Exposing Agent Tools as an MCP Server (`AgentMcpServer`)

`McpFeature` imports remote tools into an agent. `AgentMcpServer` does the inverse: it publishes an agent's `ITool` instances over MCP so any MCP client — another agent, an IDE, or a desktop assistant — can call them.

```csharp
using MyAgents.Mcp.Server;

// Publish the tools an agent already uses.
await AgentMcpServer.RunStdioAsync(
    tools: [new OrderLookupTool(orders), new RefundTool(orders)],
    name: "orders-agent",
    version: "1.0.0",
    instructions: "Read-only order lookup plus refunds.");
```

Tool names, descriptions, and `ParametersSchemaJson` are published verbatim, so a tool generated by `AgentToolGenerator` keeps its compile-time schema. `IContentTool` results keep their multi-modal parts: images and audio become `ImageContentBlock` / `AudioContentBlock`, documents and other binary data become `EmbeddedResourceBlock`, and URI images become `ResourceLinkBlock`. This is the exact inverse of the client-side mapping, so a tool round-trips through MCP without losing content.

### Hosting on a custom transport

`RunStdioAsync` is a convenience wrapper. For HTTP or any other transport, build the server yourself:

```csharp
using ModelContextProtocol.Server;

await using var transport = new StreamableHttpServerTransport(loggerFactory);
await using var server = AgentMcpServer.CreateServer(
    transport,
    tools: assembly.Tools.Build(),
    name: "orders-agent");

await server.RunAsync(cancellationToken);
```

To map the server onto an ASP.NET Core endpoint, add the `ModelContextProtocol.AspNetCore` package and register the tools from `AgentMcpServer.CreateTools(...)` in the MCP server builder.

### Composing the pieces

| Member | Purpose |
| --- | --- |
| `CreateTools(tools)` | Wraps each `ITool` in an `McpServerToolAdapter`. Rejects duplicate names. |
| `CreateOptions(tools, name, version, instructions)` | Builds `McpServerOptions` with the server identity and tool collection. |
| `CreateServer(transport, tools, name, ...)` | Creates an `McpServer` over any `ITransport`. |
| `RunStdioAsync(tools, name, ...)` | Runs the server over stdio until cancellation or client disconnect. |

A tool that throws is reported to the client as a `CallToolResult` with `IsError = true` and the exception message, so a misbehaving tool never tears down the server. Caller cancellation is always propagated.
