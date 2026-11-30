using MyAgents.Core;
using MyAgents.Core.Tools;

namespace MyAgents.Runtime.Chat;

/// <summary>Options for the provider-neutral chat client runtime.</summary>
public sealed class ChatClientRuntimeOptions
{
    /// <summary>Model ID used when an agent does not declare an <see cref="MyAgents.Core.AgentModelCapability"/>.</summary>
    public string? DefaultModelId { get; set; }

    /// <summary>Optional sampling temperature forwarded to the configured chat client.</summary>
    public float? Temperature { get; set; }

    /// <summary>Optional maximum number of output tokens requested from the model.</summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>Maximum number of model round trips allowed to complete tool calls.</summary>
    public int MaxToolRoundTrips { get; set; } = 8;

    /// <summary>
    /// Maximum degree of parallelism when executing multiple tool calls returned in a single turn.
    /// Set to 1 for sequential execution. Defaults to -1 (unbounded parallel execution).
    /// </summary>
    public int MaxParallelToolCalls { get; set; } = -1;

    /// <summary>
    /// Controls whether a tool invocation failure aborts the turn or is returned to the model
    /// as an error payload. Defaults to <see cref="ToolErrorMode.Throw"/>.
    /// </summary>
    public ToolErrorMode ToolErrorMode { get; set; } = ToolErrorMode.Throw;

    /// <summary>
    /// When <see cref="ToolErrorMode"/> is <see cref="ToolErrorMode.ReturnToModel"/>, includes the
    /// full exception (including stack trace) in the error payload. Defaults to <see langword="false"/>.
    /// </summary>
    public bool IncludeToolErrorDetails { get; set; }

    /// <summary>
    /// Runtime-wide default <see cref="AgentToolChoice"/> applied when neither the turn nor the
    /// agent declares one. <see langword="null"/> leaves the provider default (auto) in place.
    /// </summary>
    public AgentToolChoice? DefaultToolChoice { get; set; }
}
