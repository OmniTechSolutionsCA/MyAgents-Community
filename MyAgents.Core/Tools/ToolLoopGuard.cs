namespace MyAgents.Core.Tools;

/// <summary>
/// Tracks per-tool and per-signature call counts for a single turn and reports when a
/// <see cref="ToolLoopPolicy"/> limit is exceeded.
/// </summary>
/// <remarks>
/// Create one guard per turn. The guard is not thread-safe; the runtime records calls before
/// dispatching a round, so a single instance per turn is sufficient.
/// </remarks>
public sealed class ToolLoopGuard
{
    private readonly ToolLoopPolicy _policy;
    private readonly Dictionary<string, int> _callsByTool = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _callsBySignature = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates a guard for <paramref name="policy"/>.
    /// </summary>
    /// <param name="policy">The loop policy to enforce.</param>
    public ToolLoopGuard(ToolLoopPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        policy.Validate();

        _policy = policy;
    }

    /// <summary>
    /// Records a call and reports whether it is within the configured limits.
    /// </summary>
    /// <param name="toolName">The tool being called.</param>
    /// <param name="argumentsJson">The effective arguments, used for identical-call detection.</param>
    /// <returns>
    /// <see langword="null"/> when the call is within the limits; otherwise a human-readable
    /// reason describing the limit that was exceeded.
    /// </returns>
    public string? Record(string toolName, string argumentsJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(argumentsJson);

        var toolCount = _callsByTool.TryGetValue(toolName, out var existingToolCount) ? existingToolCount + 1 : 1;
        _callsByTool[toolName] = toolCount;

        var signature = string.Concat(toolName, "\u0000", argumentsJson);
        var signatureCount = _callsBySignature.TryGetValue(signature, out var existingSignatureCount)
            ? existingSignatureCount + 1
            : 1;
        _callsBySignature[signature] = signatureCount;

        if (_policy.MaxCallsPerTool > 0 && toolCount > _policy.MaxCallsPerTool)
        {
            return $"Tool '{toolName}' was called {toolCount} times in this turn, exceeding the configured limit of {_policy.MaxCallsPerTool}.";
        }

        if (_policy.MaxIdenticalToolCalls > 0 && signatureCount > _policy.MaxIdenticalToolCalls)
        {
            return $"Tool '{toolName}' was called {signatureCount} times with identical arguments in this turn, exceeding the configured limit of {_policy.MaxIdenticalToolCalls}.";
        }

        return null;
    }
}
