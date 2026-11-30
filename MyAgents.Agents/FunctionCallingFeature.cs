using MyAgents.Core;
using MyAgents.Core.Tools;

namespace MyAgents.Agents;

/// <summary>
/// Enables framework-level function calling for runtimes that return tool-call
/// envelopes as assistant messages instead of invoking tools natively.
/// </summary>
public sealed class FunctionCallingFeature : IAgentFeature
{
    private readonly FunctionCallingMiddleware _middleware;

    public FunctionCallingFeature(
        int maxToolRoundTrips = 8,
        ToolErrorMode toolErrorMode = ToolErrorMode.Throw,
        bool includeToolErrorDetails = false,
        bool terminateOnUnknownTool = false,
        int maxConsecutiveToolErrors = 3,
        ToolRetryPolicy? defaultToolRetryPolicy = null,
        ToolLoopPolicy? toolLoopPolicy = null)
    {
        _middleware = new FunctionCallingMiddleware(
            maxToolRoundTrips,
            toolErrorMode,
            includeToolErrorDetails,
            terminateOnUnknownTool,
            maxConsecutiveToolErrors,
            defaultToolRetryPolicy,
            toolLoopPolicy);
    }

    public void Contribute(AgentAssembly assembly)
    {
        assembly.Pipeline.Use(_middleware);
        assembly.Capabilities.Add(AgentCapabilities.Tools);
    }
}
