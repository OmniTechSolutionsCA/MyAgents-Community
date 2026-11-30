namespace MyAgents.Core.Tools;

/// <summary>
/// Bounds how often a single tool may be called within one turn, independently of the overall
/// round-trip limit.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="MaxCallsPerTool"/> catches a model that keeps re-calling one tool, while
/// <see cref="MaxIdenticalToolCalls"/> catches a model that repeats the exact same call with the
/// exact same arguments. Both default to <c>0</c>, which disables the check.
/// </para>
/// <para>
/// The overall number of model round-trips is bounded separately by
/// <c>ChatClientRuntimeOptions.MaxToolRoundTrips</c> and
/// <c>FunctionCallingMiddleware(maxToolRoundTrips:)</c>.
/// </para>
/// </remarks>
public sealed record ToolLoopPolicy
{
    /// <summary>
    /// Gets the maximum number of calls to a single tool within one turn. Zero disables the check.
    /// </summary>
    public int MaxCallsPerTool { get; init; }

    /// <summary>
    /// Gets the maximum number of calls to a single tool with identical arguments within one turn.
    /// Zero disables the check.
    /// </summary>
    public int MaxIdenticalToolCalls { get; init; }

    /// <summary>
    /// Gets what happens when a limit is reached.
    /// </summary>
    public ToolLoopExitBehavior ExitBehavior { get; init; } = ToolLoopExitBehavior.Error;

    /// <summary>
    /// Validates the policy, throwing when a value is out of range.
    /// </summary>
    public void Validate()
    {
        if (MaxCallsPerTool < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxCallsPerTool), MaxCallsPerTool, "MaxCallsPerTool must not be negative.");
        if (MaxIdenticalToolCalls < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxIdenticalToolCalls), MaxIdenticalToolCalls, "MaxIdenticalToolCalls must not be negative.");
        if (!Enum.IsDefined(ExitBehavior))
            throw new ArgumentOutOfRangeException(nameof(ExitBehavior), ExitBehavior, "ExitBehavior must be a defined value.");
    }
}
