namespace MyAgents.Agents;

/// <summary>
/// Propagates the active subagent session ID and delegation depth across async tool invocations
/// so nested <c>delegate_to_subagent</c> and <c>fork_subagent</c> calls cannot bypass depth limits.
/// </summary>
internal static class SubagentExecutionContext
{
    private static readonly AsyncLocal<Frame?> CurrentFrame = new();

    internal static IDisposable Push(string sessionId, int depth, int maxDelegationDepth)
    {
        var previous = CurrentFrame.Value;
        CurrentFrame.Value = new Frame(sessionId, depth, maxDelegationDepth);
        return new Scope(previous);
    }

    internal static void ValidateDepth(int childDepth)
    {
        var frame = CurrentFrame.Value;
        if (frame is not null && childDepth > frame.MaxDelegationDepth)
        {
            throw new MaxDelegationDepthExceededException(childDepth, frame.MaxDelegationDepth);
        }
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

    private sealed record Frame(string SessionId, int Depth, int MaxDelegationDepth);

    private sealed class Scope(Frame? previous) : IDisposable
    {
        public void Dispose()
        {
            CurrentFrame.Value = previous;
        }
    }
}
