using System.Threading.Channels;
using MyAgents.Core.Environments;
using MyAgents.Core.Tools;

namespace MyAgents.Testing;

/// <summary>One command invocation recorded by <see cref="FakeExecutionEnvironment"/>.</summary>
public sealed record FakeCommandInvocation(string Executable, IReadOnlyList<string> Argv, CommandSpec Spec, string? JobKey);

/// <summary>
/// Scripted in-memory execution environment for tool, job, and RFC 0020 tests (RFC 0020 §5.9). Implements the file
/// system and command runner features in memory, records every command, and can leave jobs pending so tests can
/// exercise reattachment and restore paths without processes.
/// </summary>
public sealed class FakeExecutionEnvironment : IExecutionEnvironment, ICommandRunner, IEnvironmentFileSystem
{
    private readonly object _sync = new();
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _directories = new(StringComparer.Ordinal) { "/" };
    private readonly List<FakeCommandInvocation> _invocations = new();
    private readonly List<CommandScript> _scripts = new();
    private readonly Dictionary<string, FakeCommandJob> _jobs = new(StringComparer.Ordinal);
    private long _nextJob;

    /// <summary>Creates a fake environment with configurable isolation and command capabilities.</summary>
    public FakeExecutionEnvironment(
        string providerId = "fake",
        EnvironmentIsolation isolation = EnvironmentIsolation.Container,
        CommandCapabilities capabilities =
            CommandCapabilities.StandardInput |
            CommandCapabilities.StreamingOutput |
            CommandCapabilities.Jobs |
            CommandCapabilities.ReattachJobs,
        string handle = "fake-env")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        ProviderId = providerId;
        Isolation = isolation;
        Capabilities = capabilities;
        Handle = handle;
        DefaultCommandResult = new CommandResult(
            CommandTermination.Exited, 127, string.Empty, "Executable is not scripted in the fake environment.",
            false, false, TimeSpan.Zero);
    }

    /// <inheritdoc />
    public string ProviderId { get; set; }

    /// <inheritdoc />
    public EnvironmentIsolation Isolation { get; set; }

    /// <summary>The environment handle returned by <see cref="GetHandleAsync"/>.</summary>
    public string Handle { get; set; }

    /// <inheritdoc />
    public CommandCapabilities Capabilities { get; set; }

    /// <summary>Result returned for commands with no matching script. Defaults to exit code 127.</summary>
    public CommandResult DefaultCommandResult { get; set; }

    /// <summary>All command invocations in order; starting an existing job key does not record a second invocation.</summary>
    public IReadOnlyList<FakeCommandInvocation> Invocations
    {
        get { lock (_sync) return _invocations.ToArray(); }
    }

    /// <inheritdoc />
    public ValueTask<string> GetHandleAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Handle);
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null)
            return null;
        if (serviceType == typeof(ICommandRunner) || serviceType == typeof(IEnvironmentFileSystem))
            return this;
        return null;
    }

    /// <summary>Scripts a result for a command whose executable matches <paramref name="executable"/>.</summary>
    public FakeExecutionEnvironment ScriptCommand(string executable, CommandResult result, bool keepRunning = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        return ScriptCommand(spec => string.Equals(spec.Argv[0], executable, StringComparison.OrdinalIgnoreCase), result, keepRunning);
    }

    /// <summary>Scripts a result for commands matching <paramref name="match"/>, optionally leaving the job pending.</summary>
    public FakeExecutionEnvironment ScriptCommand(
        Func<CommandSpec, bool> match,
        CommandResult result,
        bool keepRunning = false)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(result);
        lock (_sync)
            _scripts.Add(new CommandScript(match, result, keepRunning));
        return this;
    }

    /// <summary>Completes a pending job created by <see cref="StartAsync"/>.</summary>
    public bool CompleteJob(string jobKey, CommandResult result)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobKey);
        ArgumentNullException.ThrowIfNull(result);
        lock (_sync)
        {
            if (!_jobs.TryGetValue(jobKey, out var job))
                return false;
            job.Complete(result);
            return true;
        }
    }

    /// <summary>Drops all retained jobs, simulating a host restart or restore from an earlier capture.</summary>
    public void ClearJobs()
    {
        lock (_sync)
            _jobs.Clear();
    }

    /// <inheritdoc />
    public ValueTask<CommandResult> RunAsync(CommandSpec spec, CancellationToken ct = default)
    {
        ValidateSpec(spec);
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _invocations.Add(new FakeCommandInvocation(spec.Argv[0], spec.Argv.ToArray(), spec, spec.JobKey));
            var result = FindScript(spec)?.Result ?? DefaultCommandResult;
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc />
    public ValueTask<ICommandJob> StartAsync(CommandSpec spec, CancellationToken ct = default)
    {
        ValidateSpec(spec);
        ct.ThrowIfCancellationRequested();
        if (!Capabilities.HasFlag(CommandCapabilities.Jobs))
            throw new NotSupportedException("The fake environment does not declare the Jobs capability.");

        lock (_sync)
        {
            var key = spec.JobKey
                ?? AgentToolContext.Current?.OperationId
                ?? $"fake-job-{++_nextJob}";
            if (_jobs.TryGetValue(key, out var existing))
                return ValueTask.FromResult<ICommandJob>(existing);

            _invocations.Add(new FakeCommandInvocation(spec.Argv[0], spec.Argv.ToArray(), spec, key));
            var script = FindScript(spec);
            var result = script?.Result ?? DefaultCommandResult;
            var job = new FakeCommandJob(key, result, pending: script?.KeepRunning == true);
            _jobs[key] = job;
            return ValueTask.FromResult<ICommandJob>(job);
        }
    }

    /// <inheritdoc />
    public ValueTask<ICommandJob?> FindJobAsync(string jobKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobKey);
        ct.ThrowIfCancellationRequested();
        if (!Capabilities.HasFlag(CommandCapabilities.ReattachJobs))
            throw new NotSupportedException("The fake environment does not declare the ReattachJobs capability.");
        lock (_sync)
        {
            return ValueTask.FromResult<ICommandJob?>(
                _jobs.TryGetValue(jobKey, out var job) ? job : null);
        }
    }

    // ---- IEnvironmentFileSystem ----

    /// <inheritdoc />
    public ValueTask<EnvironmentFileInfo?> StatAsync(string path, CancellationToken ct = default)
    {
        var normalized = NormalizePath(path);
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (_files.TryGetValue(normalized, out var content))
                return ValueTask.FromResult<EnvironmentFileInfo?>(
                    new EnvironmentFileInfo(normalized, EnvironmentFileKind.File, content.Length, null));
            if (_directories.Contains(normalized))
                return ValueTask.FromResult<EnvironmentFileInfo?>(
                    new EnvironmentFileInfo(normalized, EnvironmentFileKind.Directory, 0, null));
            return ValueTask.FromResult<EnvironmentFileInfo?>(null);
        }
    }

    /// <inheritdoc />
    public ValueTask<ReadOnlyMemory<byte>> ReadAsync(string path, long maxBytes, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        var normalized = NormalizePath(path);
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (!_files.TryGetValue(normalized, out var content))
                throw new FileNotFoundException($"The environment file '{normalized}' does not exist.", normalized);
            if (content.LongLength > maxBytes)
                throw new EnvironmentFileTooLargeException(normalized, maxBytes);
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(content.ToArray());
        }
    }

    /// <inheritdoc />
    public ValueTask<Stream> OpenReadAsync(string path, CancellationToken ct = default)
    {
        var normalized = NormalizePath(path);
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (!_files.TryGetValue(normalized, out var content))
                throw new FileNotFoundException($"The environment file '{normalized}' does not exist.", normalized);
            return ValueTask.FromResult<Stream>(new MemoryStream(content.ToArray(), writable: false));
        }
    }

    /// <inheritdoc />
    public ValueTask WriteAsync(string path, ReadOnlyMemory<byte> content, bool createDirectories = true, CancellationToken ct = default)
    {
        var normalized = NormalizePath(path);
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            EnsureParent(normalized, createDirectories);
            if (_directories.Contains(normalized))
                throw new IOException($"The environment path '{normalized}' is a directory.");
            _files[normalized] = content.ToArray();
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask WriteAsync(string path, Stream content, bool createDirectories = true, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct).ConfigureAwait(false);
        await WriteAsync(path, buffer.ToArray(), createDirectories, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<EnvironmentFileInfo> ListAsync(
        string path,
        bool recursive = false,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var normalized = NormalizePath(path);
        ct.ThrowIfCancellationRequested();
        List<EnvironmentFileInfo>? results = null;
        lock (_sync)
        {
            if (_directories.Contains(normalized))
            {
                results = new List<EnvironmentFileInfo>();
                foreach (var directory in _directories)
                {
                    if (directory != normalized && IsChild(normalized, directory, recursive))
                        results.Add(new EnvironmentFileInfo(directory, EnvironmentFileKind.Directory, 0, null));
                }
                foreach (var pair in _files)
                {
                    if (IsChild(normalized, pair.Key, recursive))
                        results.Add(new EnvironmentFileInfo(pair.Key, EnvironmentFileKind.File, pair.Value.Length, null));
                }
                results.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Path, right.Path));
            }
        }
        if (results is null)
            yield break;

        foreach (var info in results)
        {
            ct.ThrowIfCancellationRequested();
            yield return info;
            await Task.Yield();
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteAsync(string path, bool recursive = false, CancellationToken ct = default)
    {
        var normalized = NormalizePath(path);
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (_files.Remove(normalized))
                return ValueTask.FromResult(true);
            if (!_directories.Contains(normalized))
                return ValueTask.FromResult(false);
            if (normalized == "/")
                throw new IOException("The workspace root cannot be deleted.");
            var descendants = _directories.Where(d => d != normalized && IsChild(normalized, d, recursive: true)).ToArray();
            var files = _files.Keys.Where(f => IsChild(normalized, f, recursive: true)).ToArray();
            if (!recursive && (descendants.Length > 0 || files.Length > 0))
                throw new IOException($"The environment directory '{normalized}' is not empty.");
            foreach (var file in files)
                _files.Remove(file);
            foreach (var directory in descendants.OrderByDescending(static d => d.Length))
                _directories.Remove(directory);
            _directories.Remove(normalized);
            return ValueTask.FromResult(true);
        }
    }

    private CommandScript? FindScript(CommandSpec spec)
    {
        for (var i = _scripts.Count - 1; i >= 0; i--)
        {
            if (_scripts[i].Match(spec))
                return _scripts[i];
        }
        return null;
    }

    private void EnsureParent(string normalized, bool createDirectories)
    {
        var slash = normalized.LastIndexOf('/');
        var parent = slash <= 0 ? "/" : normalized[..slash];
        if (_directories.Contains(parent))
            return;
        if (!createDirectories)
            throw new DirectoryNotFoundException($"The parent directory '{parent}' does not exist.");
        var parts = parent.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = string.Empty;
        foreach (var part in parts)
        {
            current += "/" + part;
            _directories.Add(current);
        }
    }

    private static bool IsChild(string parent, string candidate, bool recursive)
    {
        var prefix = parent == "/" ? "/" : parent + "/";
        if (!candidate.StartsWith(prefix, StringComparison.Ordinal) || candidate.Length == prefix.Length)
            return false;
        if (recursive)
            return true;
        return candidate.IndexOf('/', prefix.Length) < 0;
    }

    private static string NormalizePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Contains('\0'))
            throw new EnvironmentPathException(path, "The environment path contains a null character.");
        if (path.Contains('\\'))
            throw new EnvironmentPathException(path, "Environment paths use '/' separators relative to the workspace root.");
        if (path.Length >= 2 && path[1] == ':')
            throw new EnvironmentPathException(path, "Absolute host paths are not valid environment paths.");

        var stack = new List<string>();
        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
                continue;
            if (segment == "..")
            {
                if (stack.Count == 0)
                    throw new EnvironmentPathException(path, "The environment path escapes the workspace root.");
                stack.RemoveAt(stack.Count - 1);
                continue;
            }
            if (segment.Contains(':'))
                throw new EnvironmentPathException(path, "The environment path contains an invalid drive or stream separator.");
            stack.Add(segment);
        }

        return stack.Count == 0 ? "/" : "/" + string.Join('/', stack);
    }

    private static void ValidateSpec(CommandSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.Argv is null || spec.Argv.Count == 0)
            throw new ArgumentException("CommandSpec.Argv requires at least the executable.", nameof(spec));
        if (string.IsNullOrWhiteSpace(spec.Argv[0]))
            throw new ArgumentException("CommandSpec.Argv[0] must name an executable.", nameof(spec));
        if (spec.MaxOutputBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(spec), "CommandSpec.MaxOutputBytes must be non-negative.");
        if (spec.Timeout is { } timeout && timeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(spec), "CommandSpec.Timeout must be non-negative.");
        if (spec.WorkingDirectory is not null)
            _ = NormalizePath(spec.WorkingDirectory);
    }

    private sealed record CommandScript(Func<CommandSpec, bool> Match, CommandResult Result, bool KeepRunning);

    private sealed class FakeCommandJob : ICommandJob
    {
        private readonly TaskCompletionSource<CommandResult> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<CommandOutputChunk> _output = Channel.CreateUnbounded<CommandOutputChunk>();
        private bool _completed;

        public FakeCommandJob(string jobKey, CommandResult result, bool pending)
        {
            JobKey = jobKey;
            if (!pending)
                Complete(result);
        }

        public string JobKey { get; }

        public void Complete(CommandResult result)
        {
            if (_completed)
                return;
            _completed = true;
            if (!string.IsNullOrEmpty(result.Stdout))
                _output.Writer.TryWrite(new CommandOutputChunk(CommandOutputChannel.StandardOutput, result.Stdout));
            if (!string.IsNullOrEmpty(result.Stderr))
                _output.Writer.TryWrite(new CommandOutputChunk(CommandOutputChannel.StandardError, result.Stderr));
            _output.Writer.TryComplete();
            _completion.TrySetResult(result);
        }

        public IAsyncEnumerable<CommandOutputChunk> ReadOutputAsync(CancellationToken ct = default)
            => _output.Reader.ReadAllAsync(ct);

        public async ValueTask<CommandResult> WaitAsync(CancellationToken ct = default)
            => await _completion.Task.WaitAsync(ct).ConfigureAwait(false);

        public ValueTask KillAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Complete(new CommandResult(CommandTermination.Killed, null, string.Empty, string.Empty, false, false, TimeSpan.Zero));
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
