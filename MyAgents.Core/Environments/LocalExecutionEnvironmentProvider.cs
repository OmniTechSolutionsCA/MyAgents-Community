using System.Security.Cryptography;
using System.Text;

namespace MyAgents.Core.Environments;

/// <summary>
/// Local-directory reference execution environment provider (RFC 0019 Q1 / RFC 0020 Q1). Each run gets a workspace
/// directory under the configured root; capture copies the workspace to a provider-owned snapshot directory, restore
/// replaces the workspace from a snapshot, and suspend pauses it with a marker file. Intended for development and as a
/// runnable reference, not for untrusted code: <see cref="Isolation"/> is <see cref="EnvironmentIsolation.None"/>.
/// </summary>
public sealed class LocalExecutionEnvironmentProvider : IExecutionEnvironmentProvider, IExecutionEnvironmentServiceProvider
{
    private readonly string _root;
    private readonly string _workspaces;
    private readonly string _checkpoints;
    private readonly string _state;
    private readonly object _jobsSync = new();
    private readonly Dictionary<string, Dictionary<string, LocalCommandJob>> _jobsByWorkspace = new(StringComparer.Ordinal);

    /// <summary>Creates a local-directory provider rooted at <paramref name="rootDirectory"/>.</summary>
    public LocalExecutionEnvironmentProvider(string rootDirectory, string providerId = "local")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        _root = Path.GetFullPath(rootDirectory);
        _workspaces = Path.Combine(_root, "workspaces");
        _checkpoints = Path.Combine(_root, "checkpoints");
        _state = Path.Combine(_root, "state");
        Directory.CreateDirectory(_workspaces);
        Directory.CreateDirectory(_checkpoints);
        Directory.CreateDirectory(_state);
        ProviderId = providerId;
    }

    /// <inheritdoc />
    public string ProviderId { get; }

    /// <inheritdoc />
    public EnvironmentCapabilities Capabilities =>
        EnvironmentCapabilities.Capture |
        EnvironmentCapabilities.Suspend |
        EnvironmentCapabilities.RestoreInPlace |
        EnvironmentCapabilities.LookupByKey;

    /// <inheritdoc />
    public EnvironmentIsolation Isolation => EnvironmentIsolation.None;

    /// <inheritdoc />
    public object? GetService(IExecutionEnvironment environment, Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null)
            return null;
        if (serviceType == typeof(ICommandRunner))
            return new LocalCommandRunner(this, environment);
        if (serviceType == typeof(IEnvironmentFileSystem))
            return new LocalEnvironmentFileSystem(this, environment);
        return null;
    }

    /// <inheritdoc />
    public async ValueTask<string> AcquireAsync(
        EnvironmentSpec spec,
        string clientKey,
        EnvironmentCheckpointRef? from,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientKey);
        cancellationToken.ThrowIfCancellationRequested();

        var workspace = WorkspacePath(clientKey);
        if (from is not null)
        {
            var snapshot = CheckpointPath(from.Id);
            if (!Directory.Exists(snapshot))
                throw new EnvironmentCheckpointUnavailableException(ProviderId);

            await KillJobsAsync(workspace, cancellationToken).ConfigureAwait(false);
            PrepareWorkspace(workspace);
            CopyDirectory(snapshot, workspace);
        }
        else if (Directory.Exists(workspace))
        {
            // LookupByKey: acquiring the same client key again adopts the existing workspace.
        }
        else
        {
            Directory.CreateDirectory(workspace);
            var seed = Path.Combine(_root, "templates", spec.Template);
            if (IsSafeTemplateName(spec.Template) && Directory.Exists(seed))
                CopyDirectory(seed, workspace);
        }

        cancellationToken.ThrowIfCancellationRequested();
        File.Delete(SuspendedMarker(Hash(clientKey)));
        return workspace;
    }

    /// <inheritdoc />
    public ValueTask<string?> FindAsync(string clientKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientKey);
        cancellationToken.ThrowIfCancellationRequested();
        var workspace = WorkspacePath(clientKey);
        return ValueTask.FromResult<string?>(Directory.Exists(workspace) ? workspace : null);
    }

    /// <inheritdoc />
    public ValueTask<EnvironmentProbe> ProbeAsync(string handle, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetWorkspace(handle, out var workspace, out var keyHash))
            return ValueTask.FromResult(EnvironmentProbe.Gone);
        if (!Directory.Exists(workspace))
            return ValueTask.FromResult(EnvironmentProbe.Gone);
        return ValueTask.FromResult(File.Exists(SuspendedMarker(keyHash))
            ? EnvironmentProbe.Suspended
            : EnvironmentProbe.Running);
    }

    /// <inheritdoc />
    public ValueTask<EnvironmentCheckpointRef> CaptureAsync(
        string handle,
        string label,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetWorkspace(handle, out var workspace, out _) || !Directory.Exists(workspace))
            throw new InvalidOperationException("The local environment does not exist or has been released.");

        var id = $"cp-{Guid.NewGuid():N}";
        var snapshot = CheckpointPath(id);
        Directory.CreateDirectory(snapshot);
        CopyDirectory(workspace, snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new EnvironmentCheckpointRef(id, "directory", DateTimeOffset.UtcNow));
    }

    /// <inheritdoc />
    public async ValueTask RestoreAsync(
        string handle,
        EnvironmentCheckpointRef checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        ArgumentNullException.ThrowIfNull(checkpoint);
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = CheckpointPath(checkpoint.Id);
        if (!Directory.Exists(snapshot))
            throw new EnvironmentCheckpointUnavailableException(ProviderId);
        if (!TryGetWorkspace(handle, out var workspace, out _))
            throw new InvalidOperationException("The supplied handle is not a local environment handle.");

        await KillJobsAsync(workspace, cancellationToken).ConfigureAwait(false);
        PrepareWorkspace(workspace);
        CopyDirectory(snapshot, workspace);
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <inheritdoc />
    public ValueTask SuspendAsync(string handle, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        cancellationToken.ThrowIfCancellationRequested();
        if (TryGetWorkspace(handle, out var workspace, out var keyHash) && Directory.Exists(workspace))
        {
            Directory.CreateDirectory(_state);
            File.WriteAllText(SuspendedMarker(keyHash), string.Empty);
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask ResumeAsync(string handle, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        cancellationToken.ThrowIfCancellationRequested();
        if (TryGetWorkspace(handle, out _, out var keyHash))
            File.Delete(SuspendedMarker(keyHash));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask ReleaseAsync(string handle, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        cancellationToken.ThrowIfCancellationRequested();
        if (TryGetWorkspace(handle, out var workspace, out var keyHash))
        {
            await KillJobsAsync(workspace, cancellationToken).ConfigureAwait(false);
            if (Directory.Exists(workspace))
                Directory.Delete(workspace, recursive: true);
            File.Delete(SuspendedMarker(keyHash));
        }
    }

    /// <inheritdoc />
    public ValueTask DeleteCheckpointAsync(
        EnvironmentCheckpointRef checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = CheckpointPath(checkpoint.Id);
        if (Directory.Exists(snapshot))
            Directory.Delete(snapshot, recursive: true);
        return ValueTask.CompletedTask;
    }

    internal string ResolveWorkspace(string handle)
    {
        if (!TryGetWorkspace(handle, out var workspace, out _))
            throw new InvalidOperationException("The supplied handle is not a local environment handle.");
        if (!Directory.Exists(workspace))
            throw new InvalidOperationException("The local environment does not exist or has been released.");
        return workspace;
    }

    internal LocalCommandJob GetOrAddJob(string workspace, string key, Func<LocalCommandJob> create)
    {
        lock (_jobsSync)
        {
            if (!_jobsByWorkspace.TryGetValue(workspace, out var jobs))
                _jobsByWorkspace[workspace] = jobs = new Dictionary<string, LocalCommandJob>(StringComparer.Ordinal);
            if (jobs.TryGetValue(key, out var existing))
                return existing;
            var job = create();
            jobs[key] = job;
            return job;
        }
    }

    private async ValueTask KillJobsAsync(string workspace, CancellationToken cancellationToken)
    {
        List<LocalCommandJob> jobs;
        lock (_jobsSync)
        {
            if (!_jobsByWorkspace.Remove(workspace, out var map))
                return;
            jobs = map.Values.ToList();
        }

        foreach (var job in jobs)
        {
            try
            {
                await job.KillAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }
    }

    private string WorkspacePath(string clientKey)
        => Path.Combine(_workspaces, Hash(clientKey));

    private string CheckpointPath(string checkpointId)
    {
        if (string.IsNullOrWhiteSpace(checkpointId) ||
            checkpointId.Contains('/') ||
            checkpointId.Contains('\\') ||
            checkpointId is "." or "..")
        {
            throw new EnvironmentCheckpointUnavailableException(ProviderId);
        }

        return Path.Combine(_checkpoints, checkpointId);
    }

    private string SuspendedMarker(string clientKeyOrHash)
        => Path.Combine(_state, clientKeyOrHash + ".suspended");

    private bool TryGetWorkspace(string handle, out string workspace, out string keyHash)
    {
        workspace = string.Empty;
        keyHash = string.Empty;
        try
        {
            var full = Path.GetFullPath(handle);
            var relative = Path.GetRelativePath(_workspaces, full);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) || relative.Contains(Path.DirectorySeparatorChar))
                return false;
            workspace = full;
            keyHash = relative;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static void PrepareWorkspace(string workspace)
    {
        if (Directory.Exists(workspace))
            Directory.Delete(workspace, recursive: true);
        Directory.CreateDirectory(workspace);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var target = Path.Combine(destination, Path.GetFileName(file));
            File.Copy(file, target, overwrite: true);
        }
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            var target = Path.Combine(destination, Path.GetFileName(directory));
            CopyDirectory(directory, target);
        }
    }

    private static bool IsSafeTemplateName(string template)
        => !string.IsNullOrWhiteSpace(template) &&
            !template.Contains('/') &&
            !template.Contains('\\') &&
            template is not "." and not "..";

    private static string Hash(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
