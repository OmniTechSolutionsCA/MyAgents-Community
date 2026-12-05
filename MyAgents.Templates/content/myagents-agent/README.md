# MyAgentsApp

Scaffolded with `dotnet new myagents-agent` for the **MyAgents Community** (.NET 10 Agent Execution Runtime).

## Run the deterministic demo

```powershell
dotnet run
```

## Switch to a real model provider

Replace `new DemoChatClient()` in `Program.cs` with any `Microsoft.Extensions.AI` `IChatClient` (Ollama, OpenAI, Azure OpenAI, Anthropic, Gemini).

## Add a new tool

Add a method to `AgentTools.cs` and register it on `ToolsFeature` in `Program.cs` (or annotate with `[AgentTool]` for NativeAOT compile-time generation).
