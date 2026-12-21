namespace MyAgents.Core.Environments;

/// <summary>Optional operations an <see cref="ICommandRunner"/> supports (RFC 0020 §5.2).</summary>
[Flags]
public enum CommandCapabilities
{
    /// <summary>Runs commands without optional features.</summary>
    None = 0,

    /// <summary>The runner accepts <see cref="CommandSpec.StandardInput"/>.</summary>
    StandardInput = 1,

    /// <summary><see cref="ICommandJob.ReadOutputAsync"/> yields chunks as they are produced.</summary>
    StreamingOutput = 2,

    /// <summary><see cref="ICommandRunner.StartAsync"/> starts a long-running job.</summary>
    Jobs = 4,

    /// <summary><see cref="ICommandRunner.FindJobAsync"/> can find a job started by an earlier process.</summary>
    ReattachJobs = 8,
}

/// <summary>Describes one command to run inside an execution environment.</summary>
public sealed record CommandSpec(IReadOnlyList<string> Argv)
{
    /// <summary>Environment path (relative to the workspace root) to use as the working directory.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Environment variables overlaid on the environment's base variables.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>Text written to standard input, or null to close standard input immediately.</summary>
    public string? StandardInput { get; init; }

    /// <summary>Optional timeout after which the process tree is killed.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>Maximum bytes retained per output stream. Defaults to one MiB.</summary>
    public int MaxOutputBytes { get; init; } = 1_048_576;

    /// <summary>Durable job key; defaults to <see cref="Tools.AgentToolContext.Current"/>'s operation ID.</summary>
    public string? JobKey { get; init; }
}

/// <summary>How a command ended (RFC 0020 §5.2).</summary>
public enum CommandTermination
{
    /// <summary>The process exited normally or could not be started (exit code 127).</summary>
    Exited,

    /// <summary>The command exceeded its timeout and its process tree was killed.</summary>
    TimedOut,

    /// <summary>The command was killed by <see cref="ICommandJob.KillAsync"/>.</summary>
    Killed,

    /// <summary>The implementation had to stop the command because it flooded output faster than it could be discarded.</summary>
    OutputLimitExceeded,
}

/// <summary>Result of a command started with an <see cref="ICommandRunner"/>.</summary>
public sealed record CommandResult(
    CommandTermination Termination,
    int? ExitCode,
    string Stdout,
    string Stderr,
    bool StdoutTruncated,
    bool StderrTruncated,
    TimeSpan Duration);

/// <summary>Which output stream a chunk came from.</summary>
public enum CommandOutputChannel
{
    /// <summary>Standard output.</summary>
    StandardOutput,

    /// <summary>Standard error.</summary>
    StandardError,
}

/// <summary>One streamed output chunk from an <see cref="ICommandJob"/>.</summary>
public sealed record CommandOutputChunk(CommandOutputChannel Channel, string Text);

/// <summary>Runs commands and jobs inside an execution environment.</summary>
public interface ICommandRunner
{
    /// <summary>Optional operations this runner supports.</summary>
    CommandCapabilities Capabilities { get; }

    /// <summary>Runs a command to completion and returns its bounded result.</summary>
    ValueTask<CommandResult> RunAsync(CommandSpec spec, CancellationToken ct = default);

    /// <summary>Starts a command as a durable-keyed job. Requires <see cref="CommandCapabilities.Jobs"/>.</summary>
    ValueTask<ICommandJob> StartAsync(CommandSpec spec, CancellationToken ct = default);

    /// <summary>Finds a retained job by key. Requires <see cref="CommandCapabilities.ReattachJobs"/>.</summary>
    ValueTask<ICommandJob?> FindJobAsync(string jobKey, CancellationToken ct = default);
}

/// <summary>A long-running command keyed by its operation ID.</summary>
public interface ICommandJob : IAsyncDisposable
{
    /// <summary>The job key.</summary>
    string JobKey { get; }

    /// <summary>Yields output chunks as they are produced when streaming is supported.</summary>
    IAsyncEnumerable<CommandOutputChunk> ReadOutputAsync(CancellationToken ct = default);

    /// <summary>Waits for the job to finish and returns its result; does not start it again.</summary>
    ValueTask<CommandResult> WaitAsync(CancellationToken ct = default);

    /// <summary>Kills the job's process tree.</summary>
    ValueTask KillAsync(CancellationToken ct = default);
}

/// <summary>Kind of an entry in the environment workspace.</summary>
public enum EnvironmentFileKind
{
    /// <summary>A regular file.</summary>
    File,

    /// <summary>A directory.</summary>
    Directory,

    /// <summary>A symbolic link.</summary>
    SymbolicLink,
}

/// <summary>Metadata for an environment file or directory.</summary>
public sealed record EnvironmentFileInfo(
    string Path,
    EnvironmentFileKind Kind,
    long Length,
    DateTimeOffset? LastModified);

/// <summary>Workspace-confined file operations for an execution environment (RFC 0020 §5.3).</summary>
public interface IEnvironmentFileSystem
{
    /// <summary>Returns metadata for <paramref name="path"/>, or null when it does not exist.</summary>
    ValueTask<EnvironmentFileInfo?> StatAsync(string path, CancellationToken ct = default);

    /// <summary>Reads a whole file, throwing <see cref="EnvironmentFileTooLargeException"/> past <paramref name="maxBytes"/>.</summary>
    ValueTask<ReadOnlyMemory<byte>> ReadAsync(string path, long maxBytes, CancellationToken ct = default);

    /// <summary>Opens a file for streaming reads.</summary>
    ValueTask<Stream> OpenReadAsync(string path, CancellationToken ct = default);

    /// <summary>Atomically replaces a file with the supplied bytes.</summary>
    ValueTask WriteAsync(string path, ReadOnlyMemory<byte> content, bool createDirectories = true, CancellationToken ct = default);

    /// <summary>Atomically replaces a file with the supplied stream's contents.</summary>
    ValueTask WriteAsync(string path, Stream content, bool createDirectories = true, CancellationToken ct = default);

    /// <summary>Lists the entries under <paramref name="path"/>, optionally recursively.</summary>
    IAsyncEnumerable<EnvironmentFileInfo> ListAsync(string path, bool recursive = false, CancellationToken ct = default);

    /// <summary>Deletes a file or directory; returns false when the path does not exist.</summary>
    ValueTask<bool> DeleteAsync(string path, bool recursive = false, CancellationToken ct = default);
}

/// <summary>Optional seam for providers that expose feature implementations through <see cref="IExecutionEnvironment.GetService"/>.</summary>
public interface IExecutionEnvironmentServiceProvider
{
    /// <summary>Returns a feature or provider-native service for the supplied environment, or null when unsupported.</summary>
    object? GetService(IExecutionEnvironment environment, Type serviceType, object? serviceKey = null);
}

/// <summary>Thrown when an environment path would leave the workspace or is not a valid environment path.</summary>
public sealed class EnvironmentPathException : Exception
{
    /// <summary>Creates the exception with a message.</summary>
    public EnvironmentPathException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception for a specific environment path.</summary>
    public EnvironmentPathException(string path, string message)
        : base(message)
    {
        Path = path;
    }

    /// <summary>The rejected path, when supplied.</summary>
    public string? Path { get; }
}

/// <summary>Thrown when <see cref="IEnvironmentFileSystem.ReadAsync"/> would read past the caller's byte cap.</summary>
public sealed class EnvironmentFileTooLargeException : Exception
{
    /// <summary>Creates the exception for a file and cap.</summary>
    public EnvironmentFileTooLargeException(string path, long maxBytes)
        : base($"The environment file '{path}' is larger than the allowed {maxBytes} byte(s).")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        Path = path;
        MaxBytes = maxBytes;
    }

    /// <summary>The environment path of the file.</summary>
    public string Path { get; }

    /// <summary>The maximum number of bytes the caller allowed.</summary>
    public long MaxBytes { get; }
}

/// <summary>Thrown when command execution is refused because the environment's isolation is below the configured minimum.</summary>
public sealed class EnvironmentIsolationException : Exception
{
    /// <summary>Creates the exception for an actual and minimum isolation level.</summary>
    public EnvironmentIsolationException(EnvironmentIsolation actual, EnvironmentIsolation minimum)
        : this(actual, minimum,
            $"Command execution was refused: the environment has isolation '{actual}' but the configured minimum is '{minimum}'.")
    {
    }

    /// <summary>Creates the exception with a custom message.</summary>
    public EnvironmentIsolationException(EnvironmentIsolation actual, EnvironmentIsolation minimum, string message)
        : base(message)
    {
        Actual = actual;
        Minimum = minimum;
    }

    /// <summary>The environment's declared isolation.</summary>
    public EnvironmentIsolation Actual { get; }

    /// <summary>The minimum isolation required by configuration.</summary>
    public EnvironmentIsolation Minimum { get; }
}
