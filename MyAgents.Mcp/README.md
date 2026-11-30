# MyAgents.Mcp

Model Context Protocol integration for MyAgents Community. This package
provides MCP-facing adapters that let MyAgents components participate in
applications built with the official ModelContextProtocol .NET library.

## Client side

`McpFeature`, `McpMultiServerFeature`, and `McpHotReloadFeature` import remote
MCP tools as `ITool` adapters. `McpToolAdapter` implements `IContentTool`, so
image, audio, and embedded-resource content blocks survive the trip into the
agent instead of being flattened to text.

## Server side

`MyAgents.Mcp.Server.AgentMcpServer` publishes an agent's own tools over MCP:

```csharp
await AgentMcpServer.RunStdioAsync(tools, name: "orders-agent", version: "1.0.0");
```

`McpServerToolAdapter` maps each `ITool` to an `McpServerTool`, preserving the
tool's name, description, and `ParametersSchemaJson` verbatim, and maps
`IContentTool` results back to the matching MCP content blocks. Use
`CreateServer(transport, ...)` to host on any `ITransport` instead of stdio.

See the root README for the Community feature boundary and local build
instructions.
