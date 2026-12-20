namespace MyAgents.Agents;

/// <summary>
/// Propagates the active subagent session ID and delegation depth across async tool invocations
/// so nested <c>delegate_to_subagent</c> and <c>fork_subagent</c> calls cannot bypass depth limits.
/// </summary>
internal static class SubagentExecutionContext
{
    private static readonly AsyncLocal<Frame?> CurrentFrame = new();

    internal static IDisposable Push(string sessionId, int depth)
    {
        var previous = CurrentFrame.Value;
        CurrentFrame.Value = new Frame(sessionId, depth);
        return new Scope(previous);
    }

    internal static SubagentTask CreateChildTask(string targetAgentName, string instructions)
    {
        var frame = CurrentFrame.Value;
        return new SubagentTask(
            TaskId: Guid.NewGuid().ToString("N"),
            TargetAgentName: targetAgentName,
            Instructions: instructions,
            ParentSessionId: frame?.SessionId,
            CurrentDepth: frame is null ? 1 : frame.Depth + 1);
    }

    private sealed record Frame(string SessionId, int Depth);

    private sealed class Scope(Frame? previous) : IDisposable
    {
        public void Dispose()
        {
            CurrentFrame.Value = previous;
        }
    }
}
