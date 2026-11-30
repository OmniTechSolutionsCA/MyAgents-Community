namespace MyAgents.Core;

/// <summary>
/// Controls whether and how the model is allowed to call tools during a turn.
/// </summary>
/// <remarks>
/// Set a per-turn value with <c>context.Capabilities.Set(AgentToolChoice.Required)</c>, declare a
/// session default with <see cref="AgentToolChoiceCapability"/>, or configure a runtime-wide
/// default through the runtime options. Per-turn values win over session defaults.
/// </remarks>
public abstract record AgentToolChoice
{
    /// <summary>The model decides whether to call a tool (provider default).</summary>
    public static AgentToolChoice Auto { get; } = new AutoChoice();

    /// <summary>The model must not call any tool.</summary>
    public static AgentToolChoice None { get; } = new NoneChoice();

    /// <summary>The model must call at least one tool.</summary>
    public static AgentToolChoice Required { get; } = new RequiredChoice();

    /// <summary>
    /// The model must call the named tool.
    /// </summary>
    /// <param name="toolName">The name of the tool the model must call.</param>
    public static AgentToolChoice ForTool(string toolName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        return new SpecificToolChoice(toolName);
    }

    /// <summary>The model decides whether to call a tool.</summary>
    public sealed record AutoChoice : AgentToolChoice
    {
        /// <inheritdoc/>
        public override string ToString() => "auto";
    }

    /// <summary>The model must not call any tool.</summary>
    public sealed record NoneChoice : AgentToolChoice
    {
        /// <inheritdoc/>
        public override string ToString() => "none";
    }

    /// <summary>The model must call at least one tool.</summary>
    public sealed record RequiredChoice : AgentToolChoice
    {
        /// <inheritdoc/>
        public override string ToString() => "required";
    }

    /// <summary>The model must call a specific tool.</summary>
    /// <param name="ToolName">The name of the tool the model must call.</param>
    public sealed record SpecificToolChoice(string ToolName) : AgentToolChoice
    {
        /// <inheritdoc/>
        public override string ToString() => $"tool:{ToolName}";
    }
}
