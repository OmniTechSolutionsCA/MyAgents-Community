namespace MyAgents.Core.Environments;

/// <summary>
/// The execution environment bound to the turn running on this logical call context (RFC 0019 §5.2). The durable
/// worker sets it around a turn, after it has restored any environment capture the turn's checkpoint references.
/// </summary>
public static class ExecutionEnvironmentContext
{
    private static readonly AsyncLocal<IExecutionEnvironment?> s_current = new();

    /// <summary>The bound environment, or <see langword="null"/> when the turn has none.</summary>
    public static IExecutionEnvironment? Current => s_current.Value;

    /// <summary>Binds <paramref name="environment"/> for the lifetime of the returned scope.</summary>
    public static IDisposable Push(IExecutionEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var previous = s_current.Value;
        s_current.Value = environment;
        return new Scope(previous);
    }

    private sealed class Scope(IExecutionEnvironment? previous) : IDisposable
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
