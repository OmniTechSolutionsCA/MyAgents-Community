using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Security;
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
    /// Optional bound on how much tool output a turn carries into later provider requests and checkpoints
    /// (RFC 0016). <see langword="null"/> passes tool results through verbatim, which is the pre-3.0 behaviour.
    /// </summary>
    public ToolOutputBudget? ToolOutputBudget { get; set; }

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
    /// When <see langword="false"/> (the default), a model request for a tool that is not
    /// registered is answered with a "tool not found" payload listing the available tools, so the
    /// model can correct itself. When <see langword="true"/>, the turn fails instead.
    /// </summary>
    public bool TerminateOnUnknownTool { get; set; }

    /// <summary>Optional ambient tenant context accessor used to resolve per-tenant default budgets.</summary>
    public IAgentTenantContextAccessor? TenantContextAccessor { get; set; }

    /// <summary>Optional per-tenant quota provider used to resolve <see cref="AgentTenantQuota.DefaultBudget"/>.</summary>
    public IAgentTenantQuotaProvider? TenantQuotaProvider { get; set; }

    /// <summary>
    /// The number of consecutive tool rounds in which every call failed before the turn aborts
    /// with <see cref="MyAgents.Core.Tools.ToolErrorBudgetExceededException"/>. Only applies when
    /// <see cref="ToolErrorMode"/> is <see cref="ToolErrorMode.ReturnToModel"/>. Zero disables the
    /// budget. Defaults to 3.
    /// </summary>
    public int MaxConsecutiveToolErrors { get; set; } = 3;

    /// <summary>
    /// Runtime-wide default retry and timeout policy applied to every tool that has no override in
    /// a <see cref="MyAgents.Core.Tools.ToolPolicyRegistry"/>. <see langword="null"/> means a
    /// single attempt with no timeout.
    /// </summary>
    public ToolRetryPolicy? DefaultToolRetryPolicy { get; set; }

    /// <summary>
    /// Runtime-wide default <see cref="ToolLoopPolicy"/> bounding how often a single tool may be
    /// called within one turn. <see langword="null"/> disables the per-tool loop checks; the
    /// overall <see cref="MaxToolRoundTrips"/> limit still applies.
    /// </summary>
    public ToolLoopPolicy? DefaultToolLoopPolicy { get; set; }

    /// <summary>
    /// Runtime-wide default <see cref="AgentToolChoice"/> applied when neither the turn nor the
    /// agent declares one. <see langword="null"/> leaves the provider default (auto) in place.
    /// </summary>
    public AgentToolChoice? DefaultToolChoice { get; set; }

    /// <summary>
    /// Optional runtime-wide default <see cref="ExecutionBudget"/> bounding tokens, tool calls,
    /// and wall-clock duration per turn. Can be overridden per turn via <see cref="AgentTurnContext.Capabilities"/>.
    /// </summary>
    public ExecutionBudget? DefaultExecutionBudget { get; set; }
}
