namespace MyAgents.Core.Tools;

/// <summary>
/// Ambient information about the tool call currently executing, so a tool that writes to an external system can
/// deduplicate its own side effect across retries (RFC 0013).
/// </summary>
/// <remarks>
/// <para>
/// A turn journal records the operation ID <em>before</em> a tool executes. If the worker dies mid-call, the resumed turn
/// re-invokes the tool with the recorded ID, so <c>Set(key: operationId, …)</c> in the external system sees the same key
/// twice instead of two different writes.
/// </para>
/// <para>
/// The value flows with the logical call context, so parallel tool calls each see their own invocation.
/// </para>
/// </remarks>
public sealed record AgentToolInvocation
{
    /// <summary>Run (or session) identifier the turn belongs to.</summary>
    public required string RunId { get; init; }

    /// <summary>Model-assigned call identifier of this invocation.</summary>
    public required string CallId { get; init; }

    /// <summary>Registered tool name.</summary>
    public required string ToolName { get; init; }

    /// <summary>
    /// Stable idempotency key for this call. Identical across re-executions of the same call, including after a crash.
    /// </summary>
    public required string OperationId { get; init; }

    /// <summary>Delivery attempt number, starting at one.</summary>
    public int Attempt { get; init; } = 1;
}

/// <summary>Access to the invocation of the tool currently executing.</summary>
public static class AgentToolContext
{
    private static readonly AsyncLocal<AgentToolInvocation?> s_current = new();

    /// <summary>
    /// The invocation of the tool running on this logical call context, or <see langword="null"/> when the call did not
    /// come from an agent turn (for example a direct unit-test invocation of the tool).
    /// </summary>
    public static AgentToolInvocation? Current => s_current.Value;

    /// <summary>Sets the ambient invocation for the duration of a scope.</summary>
    public static IDisposable Push(AgentToolInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var previous = s_current.Value;
        s_current.Value = invocation;
        return new Scope(previous);
    }

    private sealed class Scope(AgentToolInvocation? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            s_current.Value = previous;
        }
    }
}
