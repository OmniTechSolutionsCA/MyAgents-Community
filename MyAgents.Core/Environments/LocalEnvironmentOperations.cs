using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using MyAgents.Core.Tools;

namespace MyAgents.Core.Environments;

internal static class LocalEnvironmentPaths
{
    public static string Resolve(string workspaceRoot, string? environmentPath)
    {
        var root = Path.GetFullPath(workspaceRoot);
        if (string.IsNullOrEmpty(environmentPath))
            return root;
        if (environmentPath.Contains('\0'))
            throw new EnvironmentPathException(environmentPath, "The environment path contains a null character.");
        if (environmentPath.Contains('\\'))
            throw new EnvironmentPathException(environmentPath, "Environment paths use '/' separators relative to the workspace root.");
        if (environmentPath.Length >= 2 && environmentPath[1] == ':')
            throw new EnvironmentPathException(environmentPath, "Absolute host paths are not valid environment paths.");

        var segments = new List<string>();
        foreach (var segment in environmentPath.Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
                continue;
            if (segment == "..")
            {
                if (segments.Count == 0)
                    throw new EnvironmentPathException(environmentPath, "The environment path escapes the workspace root.");
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            if (segment.Contains(':'))
                throw new EnvironmentPathException(environmentPath, "The environment path contains an invalid drive or stream separator.");
            segments.Add(segment);
        }

        var full = root;
        foreach (var segment in segments)
            full = Path.Combine(full, segment);
        full = Path.GetFullPath(full);
        if (!IsWithin(root, full))
            throw new EnvironmentPathException(environmentPath, "The environment path escapes the workspace root.");

        EnsureNoOutwardSymlink(root, segments, environmentPath);
        return full;
    }

    public static string ToEnvironmentPath(string workspaceRoot, string hostPath)
    {
        var relative = Path.GetRelativePath(workspaceRoot, hostPath);
        if (relative == ".")
            return "/";
        return "/" + relative.Replace('\\', '/');
    }

    public static bool IsWithin(string root, string candidate)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(candidate));
        if (relative == ".")
            return true;
        return relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative);
    }

    private static void EnsureNoOutwardSymlink(string root, List<string> segments, string environmentPath)
    {
        var current = root;
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or IOException)
            {
                return;
            }

            if ((attributes & FileAttributes.ReparsePoint) == 0)
                continue;

            FileSystemInfo info = (attributes & FileAttributes.Directory) != 0
                ? new DirectoryInfo(current)
                : new FileInfo(current);
            var target = info.LinkTarget;
            if (string.IsNullOrEmpty(target))
                continue;

            var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
            var targetFull = resolved is not null
                ? Path.GetFullPath(resolved.FullName)
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(current)!, target));
            if (!IsWithin(root, targetFull))
                throw new EnvironmentPathException(environmentPath, "The environment path resolves through a symbolic link outside the workspace.");
        }
    }
}

internal sealed class LocalEnvironmentFileSystem(
    LocalExecutionEnvironmentProvider provider,
    IExecutionEnvironment environment) : IEnvironmentFileSystem
{
    public async ValueTask<EnvironmentFileInfo?> StatAsync(string path, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ct.ThrowIfCancellationRequested();
        var workspace = await GetWorkspaceAsync(ct).ConfigureAwait(false);
        var host = LocalEnvironmentPaths.Resolve(workspace, path);
        return BuildInfo(workspace, host);
    }

    public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(string path, long maxBytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        ct.ThrowIfCancellationRequested();
        var workspace = await GetWorkspaceAsync(ct).ConfigureAwait(false);
        var host = LocalEnvironmentPaths.Resolve(workspace, path);
        await using var stream = new FileStream(
            host, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            8192, FileOptions.Asynchronous | FileOptions.SequentialScan);

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
            if (total > maxBytes)
                throw new EnvironmentFileTooLargeException(path, maxBytes);
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    public async ValueTask<Stream> OpenReadAsync(string path, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ct.ThrowIfCancellationRequested();
        var workspace = await GetWorkspaceAsync(ct).ConfigureAwait(false);
        var host = LocalEnvironmentPaths.Resolve(workspace, path);
        return new FileStream(
            host, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    public async ValueTask WriteAsync(
        string path,
        ReadOnlyMemory<byte> content,
        bool createDirectories = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ct.ThrowIfCancellationRequested();
        var workspace = await GetWorkspaceAsync(ct).ConfigureAwait(false);
        var host = PrepareTarget(workspace, path, createDirectories);
        var temp = TempPathFor(host);
        try
        {
            await using (var stream = new FileStream(
                temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(content, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            await ReplaceFileAsync(temp, host, ct).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    public async ValueTask WriteAsync(
        string path,
        Stream content,
        bool createDirectories = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(content);
        ct.ThrowIfCancellationRequested();
        var workspace = await GetWorkspaceAsync(ct).ConfigureAwait(false);
        var host = PrepareTarget(workspace, path, createDirectories);
        var temp = TempPathFor(host);
        try
        {
            await using (var stream = new FileStream(
                temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.Asynchronous))
            {
                await content.CopyToAsync(stream, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            await ReplaceFileAsync(temp, host, ct).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    private static async ValueTask ReplaceFileAsync(string temp, string host, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, host, overwrite: true);
                return;
            }
            catch (Exception exception) when ((exception is IOException or UnauthorizedAccessException) && attempt < 400)
            {
                await Task.Delay(5, ct).ConfigureAwait(false);
            }
        }
    }

    public async IAsyncEnumerable<EnvironmentFileInfo> ListAsync(
        string path,
        bool recursive = false,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ct.ThrowIfCancellationRequested();
        var workspace = await GetWorkspaceAsync(ct).ConfigureAwait(false);
        var host = LocalEnvironmentPaths.Resolve(workspace, path);
        if (!Directory.Exists(host))
            yield break;

        var results = new List<EnvironmentFileInfo>();
        Walk(host);
        foreach (var info in results.OrderBy(static item => item.Path, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            yield return info;
            await Task.Yield();
        }

        void Walk(string directory)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                var info = BuildInfo(workspace, entry);
                if (info is null)
                    continue;
                results.Add(info);
                if (recursive && info.Kind == EnvironmentFileKind.Directory)
                    Walk(entry);
            }
        }
    }

    public async ValueTask<bool> DeleteAsync(string path, bool recursive = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ct.ThrowIfCancellationRequested();
        var workspace = await GetWorkspaceAsync(ct).ConfigureAwait(false);
        var host = LocalEnvironmentPaths.Resolve(workspace, path);
        if (string.Equals(host, Path.GetFullPath(workspace), StringComparison.Ordinal))
            throw new IOException("The workspace root cannot be deleted.");

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(host);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            if ((attributes & FileAttributes.Directory) != 0)
                Directory.Delete(host, recursive: false);
            else
                File.Delete(host);
            return true;
        }

        if ((attributes & FileAttributes.Directory) != 0)
        {
            Directory.Delete(host, recursive);
            return true;
        }

        File.Delete(host);
        return true;
    }

    private async ValueTask<string> GetWorkspaceAsync(CancellationToken ct)
    {
        var handle = await environment.GetHandleAsync(ct).ConfigureAwait(false);
        return provider.ResolveWorkspace(handle);
    }

    private static string PrepareTarget(string workspace, string path, bool createDirectories)
    {
        var host = LocalEnvironmentPaths.Resolve(workspace, path);
        if (string.Equals(host, Path.GetFullPath(workspace), StringComparison.Ordinal))
            throw new IOException("The workspace root cannot be written as a file.");
        if (Directory.Exists(host))
            throw new IOException($"The environment path '{path}' is a directory.");
        var parent = Path.GetDirectoryName(host);
        if (string.IsNullOrEmpty(parent))
            throw new EnvironmentPathException(path, "The environment file path is invalid.");
        if (!Directory.Exists(parent))
        {
            if (!createDirectories)
                throw new DirectoryNotFoundException($"The parent directory for '{path}' does not exist.");
            Directory.CreateDirectory(parent);
        }
        return host;
    }

    private static string TempPathFor(string host)
        => Path.Combine(Path.GetDirectoryName(host)!, $".{Path.GetFileName(host)}.{Guid.NewGuid():N}.tmp");

    private static EnvironmentFileInfo? BuildInfo(string workspace, string host)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(host);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        var kind = (attributes & FileAttributes.ReparsePoint) != 0
            ? EnvironmentFileKind.SymbolicLink
            : (attributes & FileAttributes.Directory) != 0
                ? EnvironmentFileKind.Directory
                : EnvironmentFileKind.File;

        long length = 0;
        DateTimeOffset? modified = null;
        try
        {
            if (kind == EnvironmentFileKind.File)
            {
                var info = new FileInfo(host);
                length = info.Length;
                modified = new DateTimeOffset(DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc));
            }
            else
            {
                var info = new DirectoryInfo(host);
                modified = new DateTimeOffset(DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc));
            }
        }
        catch (IOException)
        {
        }

        return new EnvironmentFileInfo(
            LocalEnvironmentPaths.ToEnvironmentPath(workspace, host),
            kind,
            length,
            modified);
    }
}

internal sealed class LocalCommandRunner(
    LocalExecutionEnvironmentProvider provider,
    IExecutionEnvironment environment) : ICommandRunner
{
    public CommandCapabilities Capabilities =>
        CommandCapabilities.StandardInput | CommandCapabilities.StreamingOutput | CommandCapabilities.Jobs;

    public async ValueTask<CommandResult> RunAsync(CommandSpec spec, CancellationToken ct = default)
    {
        Validate(spec);
        ct.ThrowIfCancellationRequested();
        var workspace = await ResolveWorkspaceAsync(ct).ConfigureAwait(false);
        var workingDirectory = ResolveWorkingDirectory(workspace, spec.WorkingDirectory);
        await using var job = new LocalCommandJob("run", spec, workspace, workingDirectory, ct);
        return await job.WaitAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<ICommandJob> StartAsync(CommandSpec spec, CancellationToken ct = default)
    {
        Validate(spec);
        ct.ThrowIfCancellationRequested();
        var workspace = await ResolveWorkspaceAsync(ct).ConfigureAwait(false);
        var workingDirectory = ResolveWorkingDirectory(workspace, spec.WorkingDirectory);
        var jobKey = !string.IsNullOrWhiteSpace(spec.JobKey)
            ? spec.JobKey
            : !string.IsNullOrWhiteSpace(AgentToolContext.Current?.OperationId)
                ? AgentToolContext.Current.OperationId!
                : Guid.NewGuid().ToString("N");

        return provider.GetOrAddJob(
            workspace,
            jobKey,
            () => new LocalCommandJob(jobKey, spec with { JobKey = jobKey }, workspace, workingDirectory, CancellationToken.None));
    }

    public ValueTask<ICommandJob?> FindJobAsync(string jobKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobKey);
        ct.ThrowIfCancellationRequested();
        throw new NotSupportedException("The local command runner does not support the ReattachJobs capability.");
    }

    private async ValueTask<string> ResolveWorkspaceAsync(CancellationToken ct)
    {
        var handle = await environment.GetHandleAsync(ct).ConfigureAwait(false);
        return provider.ResolveWorkspace(handle);
    }

    private static string ResolveWorkingDirectory(string workspace, string? workingDirectory)
    {
        var host = LocalEnvironmentPaths.Resolve(workspace, workingDirectory);
        if (!Directory.Exists(host))
            throw new DirectoryNotFoundException("The command working directory does not exist in the environment.");
        return host;
    }

    private static void Validate(CommandSpec spec)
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
    }
}

internal sealed class LocalCommandJob : ICommandJob
{
    private readonly Process? _process;
    private readonly CancellationTokenRegistration _callerRegistration;
    private readonly CancellationTokenSource? _timeoutCts;
    private readonly Channel<CommandOutputChunk> _output = Channel.CreateUnbounded<CommandOutputChunk>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task<CommandResult> _completion;
    private readonly object _killSync = new();
    private KillReason _killReason;
    private bool _disposed;

    public LocalCommandJob(
        string jobKey,
        CommandSpec spec,
        string workspace,
        string workingDirectory,
        CancellationToken callerToken)
    {
        JobKey = jobKey;
        var startedAt = Stopwatch.GetTimestamp();

        var startInfo = new ProcessStartInfo
        {
            FileName = spec.Argv[0],
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        for (var i = 1; i < spec.Argv.Count; i++)
            startInfo.ArgumentList.Add(spec.Argv[i]);
        if (spec.Environment is not null)
        {
            foreach (var pair in spec.Environment)
                startInfo.Environment[pair.Key] = pair.Value;
        }

        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                _completion = Task.FromResult(new CommandResult(
                    CommandTermination.Exited, 127, string.Empty, "Failed to start process.", false, false, TimeSpan.Zero));
                _output.Writer.TryComplete();
                return;
            }
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            process.Dispose();
            _completion = Task.FromResult(new CommandResult(
                CommandTermination.Exited, 127, string.Empty, exception.Message, false, false,
                Stopwatch.GetElapsedTime(startedAt)));
            _output.Writer.TryComplete();
            return;
        }

        _process = process;
        _callerRegistration = callerToken.Register(static state =>
        {
            ((LocalCommandJob)state!).KillFor(KillReason.Cancelled);
        }, this);

        if (spec.Timeout is { } timeout && timeout > TimeSpan.Zero)
        {
            _timeoutCts = new CancellationTokenSource(timeout);
            _timeoutCts.Token.Register(static state =>
            {
                ((LocalCommandJob)state!).KillFor(KillReason.TimedOut);
            }, this);
        }
        else if (spec.Timeout == TimeSpan.Zero)
        {
            KillFor(KillReason.TimedOut);
        }

        var stdoutPump = PumpAsync(process.StandardOutput.BaseStream, isError: false, spec.MaxOutputBytes, _output.Writer);
        var stderrPump = PumpAsync(process.StandardError.BaseStream, isError: true, spec.MaxOutputBytes, _output.Writer);
        var inputTask = WriteInputAsync(process, spec.StandardInput);
        _completion = CompleteAsync(process, stdoutPump, stderrPump, inputTask, startedAt, callerToken);
    }

    public string JobKey { get; }

    public IAsyncEnumerable<CommandOutputChunk> ReadOutputAsync(CancellationToken ct = default)
        => _output.Reader.ReadAllAsync(ct);

    public async ValueTask<CommandResult> WaitAsync(CancellationToken ct = default)
        => await _completion.WaitAsync(ct).ConfigureAwait(false);

    public async ValueTask KillAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        KillFor(KillReason.Killed);
        if (_completion is null)
            return;
        try
        {
            await _completion.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_process is { HasExited: false })
            KillFor(KillReason.Killed);
        try
        {
            if (_completion is not null)
                await _completion.ConfigureAwait(false);
        }
        catch
        {
        }
        _callerRegistration.Dispose();
        _timeoutCts?.Dispose();
        _process?.Dispose();
    }

    private void KillFor(KillReason reason)
    {
        lock (_killSync)
        {
            if (_killReason == KillReason.None)
                _killReason = reason;
            if (_process is null || _process.HasExited)
                return;
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch
            {
            }
        }
    }

    private async Task<CommandResult> CompleteAsync(
        Process process,
        Task<PumpResult> stdoutPump,
        Task<PumpResult> stderrPump,
        Task inputTask,
        long startedAt,
        CancellationToken callerToken)
    {
        try
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            var stdout = await stdoutPump.ConfigureAwait(false);
            var stderr = await stderrPump.ConfigureAwait(false);
            try
            {
                await inputTask.ConfigureAwait(false);
            }
            catch
            {
            }

            KillReason reason;
            lock (_killSync)
                reason = _killReason;

            if (reason == KillReason.Cancelled || callerToken.IsCancellationRequested)
                throw new OperationCanceledException(callerToken);

            var termination = reason switch
            {
                KillReason.TimedOut => CommandTermination.TimedOut,
                KillReason.Killed => CommandTermination.Killed,
                _ => CommandTermination.Exited,
            };
            var exitCode = termination == CommandTermination.Exited ? (int?)process.ExitCode : null;
            return new CommandResult(
                termination,
                exitCode,
                Encoding.UTF8.GetString(stdout.Bytes),
                Encoding.UTF8.GetString(stderr.Bytes),
                stdout.Truncated,
                stderr.Truncated,
                Stopwatch.GetElapsedTime(startedAt));
        }
        finally
        {
            _output.Writer.TryComplete();
            _timeoutCts?.Cancel();
        }
    }

    private static async Task WriteInputAsync(Process process, string? standardInput)
    {
        try
        {
            if (!string.IsNullOrEmpty(standardInput))
            {
                await process.StandardInput.WriteAsync(standardInput).ConfigureAwait(false);
                await process.StandardInput.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
            }
        }
    }

    private static async Task<PumpResult> PumpAsync(
        Stream stream,
        bool isError,
        int maxOutputBytes,
        ChannelWriter<CommandOutputChunk> writer)
    {
        var buffer = new byte[8192];
        var captured = maxOutputBytes > 0 ? new MemoryStream(Math.Min(maxOutputBytes, 8192)) : null;
        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        var channel = isError ? CommandOutputChannel.StandardError : CommandOutputChannel.StandardOutput;
        var capturedBytes = 0;
        var truncated = false;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
            if (read == 0)
                break;

            var remaining = maxOutputBytes - capturedBytes;
            var take = Math.Max(0, Math.Min(read, remaining));
            if (take < read)
                truncated = true;
            if (take > 0)
            {
                captured!.Write(buffer, 0, take);
                var charCount = decoder.GetChars(buffer, 0, take, chars, 0, flush: false);
                if (charCount > 0)
                    writer.TryWrite(new CommandOutputChunk(channel, new string(chars, 0, charCount)));
                capturedBytes += take;
            }
        }

        if (maxOutputBytes > 0)
        {
            var flushChars = decoder.GetChars([], 0, 0, chars, 0, flush: true);
            if (flushChars > 0)
                writer.TryWrite(new CommandOutputChunk(channel, new string(chars, 0, flushChars)));
        }

        return new PumpResult(captured?.ToArray() ?? [], truncated);
    }

    private enum KillReason
    {
        None,
        TimedOut,
        Killed,
        Cancelled,
    }

    private sealed record PumpResult(byte[] Bytes, bool Truncated);
}
