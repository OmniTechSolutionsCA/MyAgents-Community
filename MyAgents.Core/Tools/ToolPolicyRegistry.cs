namespace MyAgents.Core.Tools;

/// <summary>
/// Holds per-tool overrides for error surfacing and retry behavior.
/// </summary>
/// <remarks>
/// Register an instance as a session service to override the runtime-wide defaults for specific
/// tools. Resolution order is: per-tool policy in this registry, then the runtime options
/// (<see cref="ToolErrorMode"/>, <see cref="ToolRetryPolicy"/>), then the built-in defaults.
/// </remarks>
public sealed class ToolPolicyRegistry
{
    private readonly Dictionary<string, ToolPolicy> _policies = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Registers or replaces the policy for <paramref name="toolName"/>.
    /// </summary>
    /// <param name="toolName">The tool name. Matching is case-insensitive.</param>
    /// <param name="policy">The policy to apply.</param>
    /// <returns>This registry, for chaining.</returns>
    public ToolPolicyRegistry Set(string toolName, ToolPolicy policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(policy);
        policy.Retry?.Validate();

        _policies[toolName] = policy;
        return this;
    }

    /// <summary>
    /// Registers or replaces the error-surfacing policy for <paramref name="toolName"/>.
    /// </summary>
    /// <param name="toolName">The tool name. Matching is case-insensitive.</param>
    /// <param name="policy">The error policy to apply.</param>
    /// <returns>This registry, for chaining.</returns>
    public ToolPolicyRegistry SetError(string toolName, ToolErrorPolicy policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(policy);

        _policies[toolName] = (_policies.TryGetValue(toolName, out var existing) ? existing : new ToolPolicy())
            with { Error = policy };
        return this;
    }

    /// <summary>
    /// Registers or replaces the retry policy for <paramref name="toolName"/>.
    /// </summary>
    /// <param name="toolName">The tool name. Matching is case-insensitive.</param>
    /// <param name="policy">The retry policy to apply.</param>
    /// <returns>This registry, for chaining.</returns>
    public ToolPolicyRegistry SetRetry(string toolName, ToolRetryPolicy policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(policy);
        policy.Validate();

        _policies[toolName] = (_policies.TryGetValue(toolName, out var existing) ? existing : new ToolPolicy())
            with { Retry = policy };
        return this;
    }

    /// <summary>
    /// Gets the policy registered for <paramref name="toolName"/>, if any.
    /// </summary>
    /// <param name="toolName">The tool name. Matching is case-insensitive.</param>
    /// <param name="policy">The registered policy when found.</param>
    /// <returns><see langword="true"/> when a policy is registered.</returns>
    public bool TryGet(string toolName, out ToolPolicy policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        return _policies.TryGetValue(toolName, out policy!);
    }
}
