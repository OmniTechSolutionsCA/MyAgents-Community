namespace MyAgents.Core;

/// <summary>
/// Declares the default <see cref="AgentToolChoice"/> for an agent session.
/// </summary>
/// <param name="Choice">The tool choice applied to every turn unless a turn overrides it.</param>
public sealed record AgentToolChoiceCapability(AgentToolChoice Choice) : IAgentCapability
{
    /// <inheritdoc/>
    public string Id => "agent.tool-choice";

    /// <inheritdoc/>
    public string Description => $"Default tool choice: {Choice}";
}
