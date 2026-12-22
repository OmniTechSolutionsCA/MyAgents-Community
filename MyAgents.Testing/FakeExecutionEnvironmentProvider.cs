using MyAgents.Core.Environments;

namespace MyAgents.Testing;

/// <summary>One call recorded by <see cref="FakeExecutionEnvironmentProvider"/>.</summary>
public sealed record FakeEnvironmentCall(
    string Operation,
    string? ClientKey = null,
    string? Handle = null,
    string? CheckpointId = null,
    string? Label = null);

/// <summary>
/// Deterministic in-memory execution environment provider for tests (RFC 0019 §5.3). Models capability combinations,
/// provider-side state and checkpoints, and injects failures per operation so tests can crash between any two steps.
/// </summary>
public sealed class FakeExecutionEnvironmentProvider : IExecutionEnvironmentProvider
{
    private readonly object _sync = new();
    private readonly Dictionary<string, FakeEnvironment> _environments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _handlesByClientKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FakeCheckpoint> _checkpoints = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<Exception>> _failures = new(StringComparer.Ordinal);
    private readonly List<FakeEnvironmentCall> _calls = new();
    private readonly TimeProvider _timeProvider;
    private long _nextHandle;
    private long _nextCheckpoint;

    /// <summary>Creates a fake provider with the supplied capabilities and isolation level.</summary>
    public FakeExecutionEnvironmentProvider(
        string providerId = "fake",
        EnvironmentCapabilities capabilities =
            EnvironmentCapabilities.Capture |
            EnvironmentCapabilities.Suspend |
            EnvironmentCapabilities.RestoreInPlace |
            EnvironmentCapabilities.LookupByKey,
        EnvironmentIsolation isolation = EnvironmentIsolation.Container,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ProviderId = providerId;
        Capabilities = capabilities;
        Isolation = isolation;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public string ProviderId { get; }

    /// <inheritdoc />
    public EnvironmentCapabilities Capabilities { get; }

    /// <inheritdoc />
    public EnvironmentIsolation Isolation { get; }

    /// <summary>All provider calls in order.</summary>
    public IReadOnlyList<FakeEnvironmentCall> Calls
    {
        get { lock (_sync) return _calls.ToArray(); }
    }

    /// <summary>All environment handles currently known to the provider and not released.</summary>
    public IReadOnlyList<string> LiveHandles
    {
        get
        {
            lock (_sync)
            {
                return _environments.Values
                    .Where(static environment => environment.Probe != EnvironmentProbe.Gone)
                    .Select(static environment => environment.Handle)
                    .ToArray();
            }
        }
    }

    /// <summary>Handle of the live environment acquired for <paramref name="clientKey"/>, if any.</summary>
    public string? FindLiveHandleForClientKey(string clientKey)
    {
        lock (_sync)
            return _handlesByClientKey.TryGetValue(clientKey, out var handle) ? handle : null;
    }

    /// <summary>Queues a failure for the next call to <paramref name="operation"/>. Operations: Acquire, Find, Probe, Capture, Restore, Suspend, Resume, Release, DeleteCheckpoint.</summary>
    public void FailNext(string operation, Exception? exception = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        lock (_sync)
        {
            if (!_failures.TryGetValue(operation, out var queue))
                _failures[operation] = queue = new Queue<Exception>();
            queue.Enqueue(exception ?? new IOException($"Injected failure for {operation}."));
        }
    }

    /// <summary>Queues <paramref name="count"/> failures for an operation.</summary>
    public void FailNext(string operation, Exception exception, int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        for (var i = 0; i < count; i++)
            FailNext(operation, exception);
    }

    /// <summary>Hook invoked with the operation name after it is recorded and before it either fails or executes.</summary>
    public Action<string>? OnCall { get; set; }

    /// <summary>Marks a provider checkpoint as permanently lost, simulating provider-side retention loss.</summary>
    public void MarkCheckpointMissing(string checkpointId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointId);
        lock (_sync)
        {
            if (_checkpoints.TryGetValue(checkpointId, out var checkpoint))
                checkpoint.Available = false;
        }
    }

    /// <summary>True when the provider still holds the checkpoint.</summary>
    public bool IsCheckpointAvailable(string checkpointId)
    {
        lock (_sync)
            return _checkpoints.TryGetValue(checkpointId, out var checkpoint) && checkpoint.Available;
    }

    /// <summary>The label passed when the checkpoint was captured.</summary>
    public string? GetCheckpointLabel(string checkpointId)
    {
        lock (_sync)
            return _checkpoints.TryGetValue(checkpointId, out var checkpoint) ? checkpoint.Label : null;
    }

    /// <summary>Reads the mutable provider-side workspace state of a handle.</summary>
    public string GetState(string handle)
    {
        lock (_sync)
        {
            if (!_environments.TryGetValue(handle, out var environment) || environment.Probe == EnvironmentProbe.Gone)
                throw new InvalidOperationException("The fake environment does not exist or has been released.");
            return environment.State;
        }
    }

    /// <summary>Mutates the provider-side workspace state of a running handle, simulating a tool effect.</summary>
    public void SetState(string handle, string state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_sync)
        {
            if (!_environments.TryGetValue(handle, out var environment) || environment.Probe == EnvironmentProbe.Gone)
                throw new InvalidOperationException("The fake environment does not exist or has been released.");
            if (environment.Probe == EnvironmentProbe.Suspended)
                throw new InvalidOperationException("The fake environment is suspended.");
            environment.State = state;
        }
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
        lock (_sync)
        {
            Record("Acquire", clientKey: clientKey, checkpointId: from?.Id);
            MaybeThrow("Acquire");

            if (from is not null && !IsAvailable(from.Id))
                throw new EnvironmentCheckpointUnavailableException(ProviderId);

            if (Capabilities.HasFlag(EnvironmentCapabilities.LookupByKey) &&
                _handlesByClientKey.TryGetValue(clientKey, out var existingHandle) &&
                _environments.TryGetValue(existingHandle, out var existing) &&
                existing.Probe != EnvironmentProbe.Gone &&
                (from is null || string.Equals(existing.DerivedFromCheckpointId, from.Id, StringComparison.Ordinal)))
            {
                return ValueTask.FromResult(existing.Handle);
            }

            var handle = $"fake-env-{++_nextHandle}";
            var state = from is null ? string.Empty : _checkpoints[from.Id].State;
            _environments[handle] = new FakeEnvironment(handle, clientKey, state)
            {
                DerivedFromCheckpointId = from?.Id,
            };
            if (Capabilities.HasFlag(EnvironmentCapabilities.LookupByKey))
                _handlesByClientKey[clientKey] = handle;
            return ValueTask.FromResult(handle);
        }
    }

    /// <inheritdoc />
    public ValueTask<string?> FindAsync(string clientKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientKey);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            Record("Find", clientKey: clientKey);
            if (!Capabilities.HasFlag(EnvironmentCapabilities.LookupByKey))
                throw new NotSupportedException("The fake provider does not declare LookupByKey.");
            MaybeThrow("Find");
            return ValueTask.FromResult(
                _handlesByClientKey.TryGetValue(clientKey, out var handle) &&
                _environments.TryGetValue(handle, out var environment) &&
                environment.Probe != EnvironmentProbe.Gone
                    ? handle
                    : null);
        }
    }

    /// <inheritdoc />
    public ValueTask<EnvironmentProbe> ProbeAsync(string handle, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            Record("Probe", handle: handle);
            MaybeThrow("Probe");
            return ValueTask.FromResult(
                _environments.TryGetValue(handle, out var environment) ? environment.Probe : EnvironmentProbe.Gone);
        }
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
        lock (_sync)
        {
            Record("Capture", handle: handle, label: label);
            if (!Capabilities.HasFlag(EnvironmentCapabilities.Capture))
                throw new NotSupportedException("The fake provider does not declare Capture.");
            MaybeThrow("Capture");
            if (!_environments.TryGetValue(handle, out var environment) || environment.Probe == EnvironmentProbe.Gone)
                throw new InvalidOperationException("The fake environment does not exist or has been released.");

            var id = $"fake-cp-{++_nextCheckpoint}";
            var checkpoint = new EnvironmentCheckpointRef(id, "fake-snapshot", _timeProvider.GetUtcNow());
            _checkpoints[id] = new FakeCheckpoint(checkpoint, environment.State, label);
            return ValueTask.FromResult(checkpoint);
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
        lock (_sync)
        {
            Record("Restore", handle: handle, checkpointId: checkpoint.Id);
            if (!Capabilities.HasFlag(EnvironmentCapabilities.RestoreInPlace))
                throw new NotSupportedException("The fake provider does not declare RestoreInPlace.");
            MaybeThrow("Restore");
            if (!IsAvailable(checkpoint.Id))
                throw new EnvironmentCheckpointUnavailableException(ProviderId);
            if (!_environments.TryGetValue(handle, out var environment) || environment.Probe == EnvironmentProbe.Gone)
                throw new InvalidOperationException("The fake environment does not exist or has been released.");

            environment.State = _checkpoints[checkpoint.Id].State;
            environment.DerivedFromCheckpointId = checkpoint.Id;
            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public ValueTask SuspendAsync(string handle, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            Record("Suspend", handle: handle);
            if (!Capabilities.HasFlag(EnvironmentCapabilities.Suspend))
                throw new NotSupportedException("The fake provider does not declare Suspend.");
            MaybeThrow("Suspend");
            if (!_environments.TryGetValue(handle, out var environment) || environment.Probe == EnvironmentProbe.Gone)
                return ValueTask.CompletedTask;
            environment.Probe = EnvironmentProbe.Suspended;
            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public ValueTask ResumeAsync(string handle, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            Record("Resume", handle: handle);
            if (!Capabilities.HasFlag(EnvironmentCapabilities.Suspend))
                throw new NotSupportedException("The fake provider does not declare Suspend.");
            MaybeThrow("Resume");
            if (!_environments.TryGetValue(handle, out var environment) || environment.Probe == EnvironmentProbe.Gone)
                return ValueTask.CompletedTask;
            environment.Probe = EnvironmentProbe.Running;
            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public ValueTask ReleaseAsync(string handle, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            Record("Release", handle: handle);
            MaybeThrow("Release");
            if (_environments.TryGetValue(handle, out var environment))
            {
                environment.Probe = EnvironmentProbe.Gone;
                if (_handlesByClientKey.TryGetValue(environment.ClientKey, out var mapped) &&
                    string.Equals(mapped, handle, StringComparison.Ordinal))
                {
                    _handlesByClientKey.Remove(environment.ClientKey);
                }
            }
            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public ValueTask DeleteCheckpointAsync(
        EnvironmentCheckpointRef checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            Record("DeleteCheckpoint", checkpointId: checkpoint.Id);
            MaybeThrow("DeleteCheckpoint");
            if (_checkpoints.TryGetValue(checkpoint.Id, out var stored))
                stored.Available = false;
            return ValueTask.CompletedTask;
        }
    }

    private bool IsAvailable(string checkpointId)
        => _checkpoints.TryGetValue(checkpointId, out var checkpoint) && checkpoint.Available;

    private void Record(
        string operation,
        string? clientKey = null,
        string? handle = null,
        string? checkpointId = null,
        string? label = null)
    {
        _calls.Add(new FakeEnvironmentCall(operation, clientKey, handle, checkpointId, label));
        OnCall?.Invoke(operation);
    }

    private void MaybeThrow(string operation)
    {
        if (_failures.TryGetValue(operation, out var queue) && queue.Count > 0)
        {
            var exception = queue.Dequeue();
            throw exception;
        }
    }

    private sealed class FakeEnvironment(string handle, string clientKey, string state)
    {
        public string Handle { get; } = handle;

        public string ClientKey { get; } = clientKey;

        public string State { get; set; } = state;

        public EnvironmentProbe Probe { get; set; } = EnvironmentProbe.Running;

        public string? DerivedFromCheckpointId { get; set; }
    }

    private sealed class FakeCheckpoint(EnvironmentCheckpointRef reference, string state, string label)
    {
        public EnvironmentCheckpointRef Reference { get; } = reference;

        public string State { get; } = state;

        public string Label { get; } = label;

        public bool Available { get; set; } = true;
    }
}
