using MyAgents.Core.Environments;

namespace MyAgents.Testing;

/// <summary>
/// Deterministic <see cref="IExecutionEnvironmentProvider"/> for tests (RFC 0019 §5.3). Each environment is an in-memory
/// set of files, so a test can check what a restore brings back. It declares any combination of capabilities, records
/// every call, and fails any call on demand, so a test can crash a run between any two provider steps.
/// </summary>
/// <remarks>
/// A failure injected with <see cref="FailNext"/> is thrown before the call has any effect. Handles are
/// <c>fake-env-N</c> and checkpoint IDs <c>fake-snap-N</c>, numbered from 1 in creation order.
/// </remarks>
public sealed class FakeExecutionEnvironmentProvider : IExecutionEnvironmentProvider
{
    /// <summary>Every capability an <see cref="IExecutionEnvironmentProvider"/> can declare.</summary>
    public const EnvironmentCapabilities AllCapabilities =
        EnvironmentCapabilities.Capture
        | EnvironmentCapabilities.Suspend
        | EnvironmentCapabilities.RestoreInPlace
        | EnvironmentCapabilities.LookupByKey;

    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, FakeEnvironment> _environments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, string>> _checkpoints = new(StringComparer.Ordinal);
    private readonly Dictionary<FakeEnvironmentOperation, Queue<Exception>> _failures = [];
    private readonly List<FakeEnvironmentCall> _calls = [];
    private int _nextEnvironment;
    private int _nextCheckpoint;

    /// <summary>Creates a fake provider.</summary>
    /// <param name="capabilities">What the provider declares. Calls outside it throw <see cref="NotSupportedException"/>.</param>
    /// <param name="providerId">The provider ID it reports.</param>
    /// <param name="clock">Clock for <see cref="EnvironmentCheckpointRef.CreatedAt"/>; the system clock when omitted.</param>
    public FakeExecutionEnvironmentProvider(
        EnvironmentCapabilities capabilities = AllCapabilities,
        string providerId = "fake",
        TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        Capabilities = capabilities;
        ProviderId = providerId;
        _clock = clock ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public string ProviderId { get; }

    /// <inheritdoc />
    public EnvironmentCapabilities Capabilities { get; }

    /// <summary>Every call made so far, in order.</summary>
    public IReadOnlyList<FakeEnvironmentCall> Calls
    {
        get
        {
            lock (_gate)
                return _calls.ToArray();
        }
    }

    /// <summary>Environments that exist (running or suspended).</summary>
    public int LiveEnvironmentCount
    {
        get
        {
            lock (_gate)
                return _environments.Count;
        }
    }

    /// <summary>Captures that exist.</summary>
    public int CheckpointCount
    {
        get
        {
            lock (_gate)
                return _checkpoints.Count;
        }
    }

    /// <summary>How many times <paramref name="operation"/> was called, including calls that failed.</summary>
    public int CallCount(FakeEnvironmentOperation operation)
    {
        lock (_gate)
            return _calls.Count(call => call.Operation == operation);
    }

    /// <summary>Makes the next call of <paramref name="operation"/> throw <paramref name="exception"/> without effect.</summary>
    public void FailNext(FakeEnvironmentOperation operation, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        lock (_gate)
        {
            if (!_failures.TryGetValue(operation, out var queue))
                _failures[operation] = queue = new Queue<Exception>();
            queue.Enqueue(exception);
        }
    }

    /// <summary>Writes a file in a running environment, as a tool would.</summary>
    public void WriteFile(string handle, string path, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);
        lock (_gate)
        {
            var environment = Live(handle);
            if (environment.Suspended)
                throw new InvalidOperationException("The fake environment is suspended.");
            environment.Files[path] = content;
        }
    }

    /// <summary>Returns a copy of the files in an existing environment.</summary>
    public IReadOnlyDictionary<string, string> ReadFiles(string handle)
    {
        lock (_gate)
            return new Dictionary<string, string>(Live(handle).Files, StringComparer.Ordinal);
    }

    /// <summary>Ends an environment as a provider timeout or TTL would, without a call from MAC.</summary>
    public void Expire(string handle)
    {
        lock (_gate)
            _environments.Remove(handle);
    }

    /// <summary>Removes a capture as provider-side data loss would, without a call from MAC.</summary>
    public void LoseCheckpoint(string checkpointId)
    {
        lock (_gate)
            _checkpoints.Remove(checkpointId);
    }

    /// <summary>Whether the capture <paramref name="checkpointId"/> exists.</summary>
    public bool HasCheckpoint(string checkpointId)
    {
        lock (_gate)
            return _checkpoints.ContainsKey(checkpointId);
    }

    /// <inheritdoc />
    public ValueTask<string> AcquireAsync(
        EnvironmentSpec spec,
        string clientKey,
        EnvironmentCheckpointRef? from,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientKey);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            Begin(new FakeEnvironmentCall(FakeEnvironmentOperation.Acquire, ClientKey: clientKey, CheckpointId: from?.Id));

            if (Supports(EnvironmentCapabilities.LookupByKey) && FindLive(clientKey) is { } existing)
                return ValueTask.FromResult(existing);

            var files = from is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(Checkpoint(from), StringComparer.Ordinal);
            var handle = $"fake-env-{++_nextEnvironment}";
            _environments[handle] = new FakeEnvironment(clientKey, files);
            return ValueTask.FromResult(handle);
        }
    }

    /// <inheritdoc />
    public ValueTask<string?> FindAsync(string clientKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientKey);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            Begin(new FakeEnvironmentCall(FakeEnvironmentOperation.Find, ClientKey: clientKey));
            Require(EnvironmentCapabilities.LookupByKey);
            return ValueTask.FromResult(FindLive(clientKey));
        }
    }

    /// <inheritdoc />
    public ValueTask<EnvironmentProbe> ProbeAsync(string handle, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            Begin(new FakeEnvironmentCall(FakeEnvironmentOperation.Probe, Handle: handle));
            var probe = !_environments.TryGetValue(handle, out var environment) ? EnvironmentProbe.Gone
                : environment.Suspended ? EnvironmentProbe.Suspended
                : EnvironmentProbe.Running;
            return ValueTask.FromResult(probe);
        }
    }

    /// <inheritdoc />
    public ValueTask<EnvironmentCheckpointRef> CaptureAsync(
        string handle,
        string label,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            Begin(new FakeEnvironmentCall(FakeEnvironmentOperation.Capture, Handle: handle, Label: label));
            Require(EnvironmentCapabilities.Capture);
            var environment = Live(handle);
            var id = $"fake-snap-{++_nextCheckpoint}";
            _checkpoints[id] = new Dictionary<string, string>(environment.Files, StringComparer.Ordinal);
            return ValueTask.FromResult(new EnvironmentCheckpointRef(id, "snapshot", _clock.GetUtcNow()));
        }
    }

    /// <inheritdoc />
    public ValueTask RestoreAsync(
        string handle,
        EnvironmentCheckpointRef checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        ArgumentNullException.ThrowIfNull(checkpoint);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            Begin(new FakeEnvironmentCall(FakeEnvironmentOperation.Restore, Handle: handle, CheckpointId: checkpoint.Id));
            Require(EnvironmentCapabilities.RestoreInPlace);
            var files = Checkpoint(checkpoint);
            var environment = Live(handle);
            environment.Files.Clear();
            foreach (var (path, content) in files)
                environment.Files[path] = content;
            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public ValueTask SuspendAsync(string handle, CancellationToken cancellationToken = default)
        => SetSuspended(FakeEnvironmentOperation.Suspend, handle, suspended: true, cancellationToken);

    /// <inheritdoc />
    public ValueTask ResumeAsync(string handle, CancellationToken cancellationToken = default)
        => SetSuspended(FakeEnvironmentOperation.Resume, handle, suspended: false, cancellationToken);

    /// <inheritdoc />
    public ValueTask ReleaseAsync(string handle, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            Begin(new FakeEnvironmentCall(FakeEnvironmentOperation.Release, Handle: handle));
            _environments.Remove(handle);
            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public ValueTask DeleteCheckpointAsync(EnvironmentCheckpointRef checkpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            Begin(new FakeEnvironmentCall(FakeEnvironmentOperation.DeleteCheckpoint, CheckpointId: checkpoint.Id));
            _checkpoints.Remove(checkpoint.Id);
            return ValueTask.CompletedTask;
        }
    }

    private ValueTask SetSuspended(
        FakeEnvironmentOperation operation,
        string handle,
        bool suspended,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            Begin(new FakeEnvironmentCall(operation, Handle: handle));
            Require(EnvironmentCapabilities.Suspend);
            Live(handle).Suspended = suspended;
            return ValueTask.CompletedTask;
        }
    }

    // Records the call, then throws an injected failure before the call has any effect.
    private void Begin(FakeEnvironmentCall call)
    {
        _calls.Add(call);
        if (_failures.TryGetValue(call.Operation, out var queue) && queue.TryDequeue(out var failure))
            throw failure;
    }

    private bool Supports(EnvironmentCapabilities capability) => (Capabilities & capability) == capability;

    private void Require(EnvironmentCapabilities capability)
    {
        if (!Supports(capability))
            throw new NotSupportedException($"The fake provider was not declared with {capability}.");
    }

    private FakeEnvironment Live(string handle) =>
        _environments.TryGetValue(handle, out var environment)
            ? environment
            : throw new InvalidOperationException("The fake environment does not exist.");

    private Dictionary<string, string> Checkpoint(EnvironmentCheckpointRef checkpoint) =>
        _checkpoints.TryGetValue(checkpoint.Id, out var files)
            ? files
            : throw new EnvironmentCheckpointUnavailableException(ProviderId);

    private string? FindLive(string clientKey) =>
        _environments.FirstOrDefault(pair => pair.Value.ClientKey == clientKey).Key;

    private sealed class FakeEnvironment(string clientKey, Dictionary<string, string> files)
    {
        public string ClientKey { get; } = clientKey;

        public Dictionary<string, string> Files { get; } = files;

        public bool Suspended { get; set; }
    }
}
