namespace MyAgentsApp;

/// <summary>
/// Add your agent tools here. Register them in Program.cs via ToolsFeature.AddFunction(...)
/// or annotate methods with [AgentTool] for NativeAOT compile-time schema generation.
/// </summary>
internal static class AgentTools
{
    public static string GetUtcTime() => DateTimeOffset.UtcNow.ToString("O");
}
