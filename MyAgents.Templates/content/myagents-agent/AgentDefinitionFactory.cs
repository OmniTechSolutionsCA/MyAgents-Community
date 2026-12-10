using MyAgents.Agents;
using MyAgents.Core;

namespace MyAgentsApp;

/// <summary>Composes the agent definition shared by every entry point of this app.</summary>
internal static class AgentDefinitionFactory
{
    /// <summary>Creates the agent definition with its tools (see <see cref="AgentTools"/> to add your own).</summary>
    public static AgentDefinition Create()
    {
        var tools = new ToolsFeature()
            .AddFunction(AgentTools.GetUtcTime,
                name: "get_utc_time",
                description: "Returns the current UTC timestamp in ISO-8601 format.");

        return new AgentDefinition("MyAgentsApp", [tools]);
    }
}
