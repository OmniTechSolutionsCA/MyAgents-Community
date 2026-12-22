using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyAgents.Core.Environments;
using MyAgents.Core.Execution;

namespace MyAgents.Runtime.Workers;

internal interface IEnvironmentRuntimeSession : IExecutionEnvironment, IDisposable
{
    ValueTask PrepareResumeAsync(string? environmentCheckpointId, CancellationToken cancellationToken = default);

    ITurnCheckpointSink DecorateCheckpointSink(ITurnCheckpointSink inner);

    ValueTask<string?> CaptureEnvironmentAsync(string label, CancellationToken cancellationToken = default);

    ValueTask ApplySuspendPolicyAsync(CancellationToken cancellationToken = default);

    ValueTask ApplyTerminalPolicyAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Coordinates durable execution environment bindings for worker runs (RFC 0019): lazy acquisition, ownership via the
/// run lease's fencing token, checkpoint pairing, and suspend/terminal lifecycle actions.
/// </summary>
public sealed class ExecutionEnvironmentCoordinator
{
    private readonly IExecutionEnvironmentStore _store;
    private readonly Dictionary<string, IExecutionEnvironmentProvider> _providers;
    private readonly ExecutionEnvironmentOptions _options;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates a coordinator over the configured store and providers.</summary>
    public ExecutionEnvironmentCoordinator(
        IExecutionEnvironmentStore store,
        IEnumerable<IExecutionEnvironmentProvider> providers,
        IOptions<ExecutionEnvironmentOptions> options,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _options.Validate();
        _timeProvider = timeProvider ?? TimeProvider.System;

        var map = new Dictionary<string, IExecutionEnvironmentProvider>(StringComparer.Ordinal);
        foreach (var provider in providers)
        {
            ArgumentNullException.ThrowIfNull(provider);
            ArgumentException.ThrowIfNullOrWhiteSpace(provider.ProviderId);
            if (!map.TryAdd(provider.ProviderId, provider))
                throw new InvalidOperationException(
                    $"More than one execution environment provider is registered with ID '{provider.ProviderId}'.");
        }

        _providers = map;
    }

    internal IExecutionEnvironmentStore Store => _store;

    internal ExecutionEnvironmentOptions Options => _options;

    internal TimeProvider TimeProvider => _timeProvider;

    /// <summary>
    /// Creates the ambient environment for one claimed run. Nothing is acquired or read from the store until the run
    /// asks for its handle or resumes from a checkpoint.
    /// </summary>
    public IExecutionEnvironment CreateEnvironment(AgentRunLease lease)
        => CreateRunSession(lease);

    internal IEnvironmentRuntimeSession CreateRunSession(AgentRunLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return new RunEnvironmentSession(this, lease);
    }

    internal IExecutionEnvironmentProvider ResolveProvider(string providerId)
    {
        if (!_providers.TryGetValue(providerId, out var provider))
            throw new InvalidOperationException(
                $"No execution environment provider is registered with ID '{providerId}'.");
        return provider;
    }

    internal EnvironmentSpec ResolveSpec(ExecutionEnvironmentBinding? binding)
    {
        if (binding is not null)
        {
            var provider = ResolveProvider(binding.ProviderId);
            return _options.Spec is { } configured && string.Equals(configured.ProviderId, binding.ProviderId, StringComparison.Ordinal)
                ? configured
                : new EnvironmentSpec(binding.ProviderId, _options.DefaultTemplate);
        }

        if (_options.Spec is { } spec)
        {
            _ = ResolveProvider(spec.ProviderId);
            return spec;
        }

        if (_providers.Count == 1)
        {
            var only = _providers.Values.Single();
            return new EnvironmentSpec(only.ProviderId, _options.DefaultTemplate);
        }

        throw new InvalidOperationException(
            "No execution environment spec is configured. Register one with UseSpec before the run acquires an environment.");
    }

    private sealed class RunEnvironmentSession : IEnvironmentRuntimeSession
    {
        private const int EnvironmentPayloadVersion = 3;

        private readonly ExecutionEnvironmentCoordinator _coordinator;
        private readonly AgentRunLease _lease;
        private readonly SemaphoreSlim _gate = new(1, 1);

        private ExecutionEnvironmentBinding? _binding;
        private IExecutionEnvironmentProvider? _provider;
        private EnvironmentSpec? _spec;
        private string? _handle;
        private bool _prepared;
        private bool _released;

        public RunEnvironmentSession(ExecutionEnvironmentCoordinator coordinator, AgentRunLease lease)
        {
            _coordinator = coordinator;
            _lease = lease;
        }

        public void Dispose() => _gate.Dispose();

        public string ProviderId => _binding?.ProviderId ?? _spec?.ProviderId ?? TryResolveSpec()?.ProviderId ?? string.Empty;

        public EnvironmentIsolation Isolation
        {
            get
            {
                if (_provider is not null)
                    return _provider.Isolation;
                if (TryResolveProvider() is { } provider)
                    return provider.Isolation;
                return EnvironmentIsolation.None;
            }
        }

        public async ValueTask<string> GetHandleAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await EnsurePreparedLockedAsync(null, cancellationToken).ConfigureAwait(false);
                if (_handle is not null)
                    return _handle;

                await AcquireFreshLockedAsync(from: null, cancellationToken).ConfigureAwait(false);
                return _handle!;
            }
            finally
            {
                _gate.Release();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            ArgumentNullException.ThrowIfNull(serviceType);
            var provider = _provider ?? TryResolveProvider();
            var service = provider switch
            {
                IExecutionEnvironmentServiceProvider featureProvider => featureProvider.GetService(this, serviceType, serviceKey),
                IServiceProvider serviceProvider => serviceProvider.GetService(serviceType),
                IExecutionEnvironment environment => environment.GetService(serviceType, serviceKey),
                _ => null,
            };
            if (service is ICommandRunner commandRunner)
                return new IsolationGatedCommandRunner(commandRunner, this, _coordinator._options);
            return service;
        }

        public async ValueTask PrepareResumeAsync(
            string? environmentCheckpointId,
            CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await EnsurePreparedLockedAsync(environmentCheckpointId, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public ITurnCheckpointSink DecorateCheckpointSink(ITurnCheckpointSink inner)
        {
            ArgumentNullException.ThrowIfNull(inner);
            return new EnvironmentCheckpointSink(this, inner);
        }

        public async ValueTask<string?> CaptureEnvironmentAsync(
            string label,
            CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_handle is null)
                    return null;
                return await CaptureLockedAsync(label, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        internal async ValueTask<string?> GetLatestCheckpointIdAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return _binding is { Checkpoints.Count: > 0 } binding ? binding.Checkpoints[^1].Id : null;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async ValueTask ApplySuspendPolicyAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_handle is null || _binding is null || _provider is null)
                    return;

                switch (_coordinator._options.SuspendPolicy)
                {
                    case EnvironmentSuspendPolicy.KeepRunning:
                        return;

                    case EnvironmentSuspendPolicy.Suspend:
                        if (!_provider.Capabilities.HasFlag(EnvironmentCapabilities.Suspend))
                            return;
                        await _provider.SuspendAsync(_handle, cancellationToken).ConfigureAwait(false);
                        await TrySaveBindingLockedAsync(
                            _binding with { Status = EnvironmentBindingStatus.Suspended, FencingToken = _lease.FencingToken },
                            throwOnConflict: false,
                            cancellationToken).ConfigureAwait(false);
                        return;

                    case EnvironmentSuspendPolicy.CaptureAndRelease:
                        await ReleaseLockedAsync(cancellationToken).ConfigureAwait(false);
                        return;

                    default:
                        throw new InvalidOperationException(
                            $"Unsupported suspend policy '{_coordinator._options.SuspendPolicy}'.");
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        public async ValueTask ApplyTerminalPolicyAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_binding is null || _provider is null || _released)
                    return;
                if (_handle is null)
                {
                    await CloseHandlelessBindingLockedAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }

                switch (_coordinator._options.TerminalPolicy)
                {
                    case EnvironmentTerminalPolicy.Release:
                        await ReleaseLockedAsync(cancellationToken).ConfigureAwait(false);
                        return;

                    case EnvironmentTerminalPolicy.CaptureThenRelease:
                        try
                        {
                            if (_provider.Capabilities.HasFlag(EnvironmentCapabilities.Capture))
                                await CaptureLockedAsync("terminal", cancellationToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            await ReleaseLockedAsync(cancellationToken).ConfigureAwait(false);
                        }
                        return;

                    case EnvironmentTerminalPolicy.Retain:
                        if (_binding.Status == EnvironmentBindingStatus.Released || _released)
                            return;
                        var retainUntil = _coordinator._timeProvider.GetUtcNow() + _coordinator._options.RetainedDuration;
                        await TrySaveBindingLockedAsync(
                            _binding with { RetainedUntil = retainUntil, FencingToken = _lease.FencingToken },
                            throwOnConflict: false,
                            cancellationToken).ConfigureAwait(false);
                        return;

                    default:
                        throw new InvalidOperationException(
                            $"Unsupported terminal policy '{_coordinator._options.TerminalPolicy}'.");
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        private async ValueTask EnsurePreparedLockedAsync(
            string? environmentCheckpointId,
            CancellationToken cancellationToken)
        {
            if (_prepared)
                return;

            var existing = await _coordinator._store.GetAsync(_lease.RunId, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                _binding = existing;
                _provider = _coordinator.ResolveProvider(existing.ProviderId);
                _spec = _coordinator.ResolveSpec(existing);
                _handle = existing.Handle;
                _released = existing.Status == EnvironmentBindingStatus.Released;

                var owned = existing with { FencingToken = _lease.FencingToken };
                if (!await TrySaveBindingLockedAsync(owned, throwOnConflict: true, cancellationToken).ConfigureAwait(false))
                    throw new InvalidOperationException("The execution environment binding is owned by another worker.");
            }
            else
            {
                _spec = _coordinator.ResolveSpec(binding: null);
                _provider = _coordinator.ResolveProvider(_spec.ProviderId);
            }

            _prepared = true;

            if (environmentCheckpointId is not null)
                await RestoreCommittedLockedAsync(environmentCheckpointId, cancellationToken).ConfigureAwait(false);
            else if (_binding is not null)
                await ReattachOrAcquireLockedAsync(cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask RestoreCommittedLockedAsync(
            string environmentCheckpointId,
            CancellationToken cancellationToken)
        {
            if (_provider is null || _spec is null)
                throw new InvalidOperationException("The execution environment provider is not configured.");

            if (_binding is null)
                throw new EnvironmentCheckpointUnavailableException(_spec.ProviderId);

            var index = -1;
            for (var i = 0; i < _binding.Checkpoints.Count; i++)
            {
                if (string.Equals(_binding.Checkpoints[i].Id, environmentCheckpointId, StringComparison.Ordinal))
                {
                    index = i;
                    break;
                }
            }

            if (index < 0)
                throw new EnvironmentCheckpointUnavailableException(_provider.ProviderId);

            var target = _binding.Checkpoints[index];
            var oldHandle = _binding.Handle;
            var restored = false;

            if (_provider.Capabilities.HasFlag(EnvironmentCapabilities.RestoreInPlace) && oldHandle is not null)
            {
                var probe = await _provider.ProbeAsync(oldHandle, cancellationToken).ConfigureAwait(false);
                if (probe == EnvironmentProbe.Running)
                {
                    await _provider.RestoreAsync(oldHandle, target, cancellationToken).ConfigureAwait(false);
                    restored = true;
                    _handle = oldHandle;
                }
                else if (probe == EnvironmentProbe.Suspended)
                {
                    await _provider.ResumeAsync(oldHandle, cancellationToken).ConfigureAwait(false);
                    await _provider.RestoreAsync(oldHandle, target, cancellationToken).ConfigureAwait(false);
                    restored = true;
                    _handle = oldHandle;
                }
            }

            if (!restored)
            {
                var replacement = await AcquireFromCheckpointLockedAsync(target, cancellationToken).ConfigureAwait(false);
                if (oldHandle is not null && !string.Equals(oldHandle, replacement, StringComparison.Ordinal))
                    await _provider.ReleaseAsync(oldHandle, cancellationToken).ConfigureAwait(false);
            }

            // Captures recorded after the committed one were never referenced by a committed checkpoint.
            var newer = _binding.Checkpoints.Skip(index + 1).ToArray();
            foreach (var checkpoint in newer)
                await _provider.DeleteCheckpointAsync(checkpoint, cancellationToken).ConfigureAwait(false);

            var retained = _binding.Checkpoints.Take(index + 1).ToArray();
            await TrySaveBindingLockedAsync(
                _binding with
                {
                    Handle = _handle,
                    Status = EnvironmentBindingStatus.Active,
                    Checkpoints = retained,
                    RetainedUntil = null,
                    FencingToken = _lease.FencingToken,
                },
                throwOnConflict: true,
                cancellationToken).ConfigureAwait(false);
            _released = false;
        }

        private async ValueTask ReattachOrAcquireLockedAsync(CancellationToken cancellationToken)
        {
            if (_provider is null || _spec is null || _binding is null)
                return;

            if (_binding.Status == EnvironmentBindingStatus.Acquiring && _binding.Handle is null)
            {
                if (_provider.Capabilities.HasFlag(EnvironmentCapabilities.LookupByKey))
                {
                    var found = await _provider.FindAsync(_binding.ClientKey, cancellationToken).ConfigureAwait(false);
                    if (found is not null)
                    {
                        var probe = await _provider.ProbeAsync(found, cancellationToken).ConfigureAwait(false);
                        if (probe != EnvironmentProbe.Gone)
                        {
                            if (probe == EnvironmentProbe.Suspended)
                                await _provider.ResumeAsync(found, cancellationToken).ConfigureAwait(false);
                            await SaveActiveLockedAsync(found, cancellationToken).ConfigureAwait(false);
                            return;
                        }
                    }
                }

                await AcquireFreshLockedAsync(from: null, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (_binding.Handle is not null)
            {
                var probe = await _provider.ProbeAsync(_binding.Handle, cancellationToken).ConfigureAwait(false);
                if (probe != EnvironmentProbe.Gone)
                {
                    if (probe == EnvironmentProbe.Suspended)
                        await _provider.ResumeAsync(_binding.Handle, cancellationToken).ConfigureAwait(false);
                    _handle = _binding.Handle;
                    _released = false;
                    if (_binding.Status is not EnvironmentBindingStatus.Active)
                    {
                        await SaveActiveLockedAsync(_binding.Handle, cancellationToken).ConfigureAwait(false);
                    }
                    return;
                }
            }

            await AcquireFreshLockedAsync(from: null, cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask AcquireFreshLockedAsync(
            EnvironmentCheckpointRef? from,
            CancellationToken cancellationToken)
        {
            if (_provider is null || _spec is null)
                throw new InvalidOperationException("The execution environment provider is not configured.");

            var binding = _binding ?? new ExecutionEnvironmentBinding(
                BindingKey: _lease.RunId,
                ScopeKey: _lease.Request.ScopeKey,
                ProviderId: _provider.ProviderId,
                ClientKey: $"{_lease.RunId}:env",
                Handle: null,
                Status: EnvironmentBindingStatus.Acquiring,
                Checkpoints: Array.Empty<EnvironmentCheckpointRef>(),
                FencingToken: _lease.FencingToken,
                Version: 0);
            _binding = binding;

            var intent = binding with
            {
                Handle = null,
                Status = EnvironmentBindingStatus.Acquiring,
                RetainedUntil = null,
                FencingToken = _lease.FencingToken,
            };
            if (!await TrySaveBindingLockedAsync(intent, throwOnConflict: true, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The execution environment binding is owned by another worker.");
            _released = false;

            var handle = await _provider.AcquireAsync(_spec, _binding.ClientKey, from, cancellationToken).ConfigureAwait(false);
            await SaveActiveLockedAsync(handle, cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask<string> AcquireFromCheckpointLockedAsync(
            EnvironmentCheckpointRef checkpoint,
            CancellationToken cancellationToken)
        {
            if (_provider is null || _spec is null || _binding is null)
                throw new EnvironmentCheckpointUnavailableException(_spec?.ProviderId ?? string.Empty);

            var intent = _binding with
            {
                Status = EnvironmentBindingStatus.Acquiring,
                RetainedUntil = null,
                FencingToken = _lease.FencingToken,
            };
            if (!await TrySaveBindingLockedAsync(intent, throwOnConflict: true, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The execution environment binding is owned by another worker.");
            _released = false;

            var handle = await _provider.AcquireAsync(_spec, _binding.ClientKey, checkpoint, cancellationToken).ConfigureAwait(false);
            await SaveActiveLockedAsync(handle, cancellationToken).ConfigureAwait(false);
            return handle;
        }

        private async ValueTask SaveActiveLockedAsync(string handle, CancellationToken cancellationToken)
        {
            if (_binding is null)
                throw new InvalidOperationException("No execution environment binding exists.");

            var active = _binding with
            {
                Handle = handle,
                Status = EnvironmentBindingStatus.Active,
                RetainedUntil = null,
                FencingToken = _lease.FencingToken,
            };
            if (!await TrySaveBindingLockedAsync(active, throwOnConflict: true, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The execution environment binding is owned by another worker.");
            _handle = handle;
            _released = false;
        }

        private async ValueTask<string?> CaptureLockedAsync(string label, CancellationToken cancellationToken)
        {
            if (_provider is null || _binding is null || _handle is null)
                return null;
            if (!_provider.Capabilities.HasFlag(EnvironmentCapabilities.Capture))
                return null;

            var checkpoint = await _provider.CaptureAsync(_handle, label, cancellationToken).ConfigureAwait(false);
            var updated = _binding with
            {
                Checkpoints = _binding.Checkpoints.Concat(new[] { checkpoint }).ToArray(),
                FencingToken = _lease.FencingToken,
            };
            if (!await TrySaveBindingLockedAsync(updated, throwOnConflict: true, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The execution environment binding changed before the capture could be recorded.");
            return checkpoint.Id;
        }

        private async ValueTask CloseHandlelessBindingLockedAsync(CancellationToken cancellationToken)
        {
            if (_binding is null || _provider is null || _binding.Status == EnvironmentBindingStatus.Released)
                return;

            var lookup = _provider.Capabilities.HasFlag(EnvironmentCapabilities.LookupByKey);
            if (_binding.Status == EnvironmentBindingStatus.Acquiring && !lookup)
                return;

            var handle = _binding.Handle;
            if (handle is null && lookup)
                handle = await _provider.FindAsync(_binding.ClientKey, cancellationToken).ConfigureAwait(false);

            if (handle is not null)
            {
                var releasing = _binding with
                {
                    Handle = handle,
                    Status = EnvironmentBindingStatus.Releasing,
                    FencingToken = _lease.FencingToken,
                };
                if (!await TrySaveBindingLockedAsync(releasing, throwOnConflict: false, cancellationToken).ConfigureAwait(false))
                    return;
                await _provider.ReleaseAsync(handle, cancellationToken).ConfigureAwait(false);
                await TrySaveBindingLockedAsync(
                    _binding with
                    {
                        Handle = null,
                        Status = EnvironmentBindingStatus.Released,
                        RetainedUntil = null,
                        FencingToken = _lease.FencingToken,
                    },
                    throwOnConflict: false,
                    cancellationToken).ConfigureAwait(false);
                _released = true;
                return;
            }

            await TrySaveBindingLockedAsync(
                _binding with
                {
                    Handle = null,
                    Status = EnvironmentBindingStatus.Released,
                    RetainedUntil = null,
                    FencingToken = _lease.FencingToken,
                },
                throwOnConflict: false,
                cancellationToken).ConfigureAwait(false);
            _released = true;
        }

        private async ValueTask ReleaseLockedAsync(CancellationToken cancellationToken)
        {
            if (_provider is null || _binding is null || _handle is null || _released)
                return;

            var releasing = _binding with
            {
                Status = EnvironmentBindingStatus.Releasing,
                FencingToken = _lease.FencingToken,
            };
            if (!await TrySaveBindingLockedAsync(releasing, throwOnConflict: false, cancellationToken).ConfigureAwait(false))
                return;

            await _provider.ReleaseAsync(_handle, cancellationToken).ConfigureAwait(false);

            var released = _binding! with
            {
                Handle = null,
                Status = EnvironmentBindingStatus.Released,
                RetainedUntil = null,
                FencingToken = _lease.FencingToken,
            };
            await TrySaveBindingLockedAsync(released, throwOnConflict: false, cancellationToken).ConfigureAwait(false);
            _handle = null;
            _released = true;
        }

        private async ValueTask<bool> TrySaveBindingLockedAsync(
            ExecutionEnvironmentBinding binding,
            bool throwOnConflict,
            CancellationToken cancellationToken)
        {
            var previousVersion = binding.Version;
            var saved = await _coordinator._store.TrySaveAsync(binding, cancellationToken).ConfigureAwait(false);
            if (saved)
            {
                _binding = binding with { Version = previousVersion + 1 };
                return true;
            }

            if (throwOnConflict)
                throw new InvalidOperationException("The execution environment binding could not be updated because it changed or is owned by another worker.");
            return false;
        }

        private EnvironmentSpec? TryResolveSpec()
        {
            try
            {
                return _spec ?? _coordinator.ResolveSpec(_binding);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        private IExecutionEnvironmentProvider? TryResolveProvider()
        {
            try
            {
                var spec = TryResolveSpec();
                return spec is null ? null : _coordinator.ResolveProvider(spec.ProviderId);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        private sealed class IsolationGatedCommandRunner(
            ICommandRunner inner,
            RunEnvironmentSession session,
            ExecutionEnvironmentOptions options) : ICommandRunner
        {
            public CommandCapabilities Capabilities => inner.Capabilities;

            public ValueTask<CommandResult> RunAsync(CommandSpec spec, CancellationToken ct = default)
            {
                EnsureAllowed();
                return inner.RunAsync(spec, ct);
            }

            public ValueTask<ICommandJob> StartAsync(CommandSpec spec, CancellationToken ct = default)
            {
                EnsureAllowed();
                return inner.StartAsync(spec, ct);
            }

            public ValueTask<ICommandJob?> FindJobAsync(string jobKey, CancellationToken ct = default)
            {
                EnsureAllowed();
                return inner.FindJobAsync(jobKey, ct);
            }

            private void EnsureAllowed()
            {
                if (options.AllowUnisolatedCommands)
                    return;
                var actual = session.Isolation;
                if ((int)actual < (int)options.MinimumIsolationForCommands)
                    throw new EnvironmentIsolationException(actual, options.MinimumIsolationForCommands);
            }
        }

        private sealed class EnvironmentCheckpointSink(
            RunEnvironmentSession session,
            ITurnCheckpointSink inner) : ITurnCheckpointSink
        {
            public async ValueTask SaveAsync(
                AgentTurnCheckpoint checkpoint,
                CancellationToken cancellationToken = default)
            {
                if (ShouldCapture(checkpoint.Boundary))
                {
                    var label = checkpoint.Boundary == AgentTurnCheckpointBoundary.ApprovalSuspended
                        ? "approval-suspended"
                        : $"round-{checkpoint.CompletedRounds}";
                    var environmentCheckpointId = await session.CaptureEnvironmentAsync(label, cancellationToken)
                        .ConfigureAwait(false);
                    if (environmentCheckpointId is not null)
                    {
                        checkpoint = checkpoint with
                        {
                            EnvironmentCheckpointId = environmentCheckpointId,
                            Version = Math.Max(checkpoint.Version, EnvironmentPayloadVersion),
                        };
                    }
                }
                else if (checkpoint.Boundary == AgentTurnCheckpointBoundary.ToolIntent &&
                    session._coordinator._options.CapturePolicy == EnvironmentCapturePolicy.EveryRound)
                {
                    var environmentCheckpointId = await session.GetLatestCheckpointIdAsync(cancellationToken)
                        .ConfigureAwait(false);
                    if (environmentCheckpointId is not null)
                    {
                        checkpoint = checkpoint with
                        {
                            EnvironmentCheckpointId = environmentCheckpointId,
                            Version = Math.Max(checkpoint.Version, EnvironmentPayloadVersion),
                        };
                    }
                }

                await inner.SaveAsync(checkpoint, cancellationToken).ConfigureAwait(false);
            }

            private bool ShouldCapture(AgentTurnCheckpointBoundary boundary)
                => session._coordinator._options.CapturePolicy switch
                {
                    EnvironmentCapturePolicy.OnSuspend => boundary == AgentTurnCheckpointBoundary.ApprovalSuspended,
                    EnvironmentCapturePolicy.EveryRound => boundary == AgentTurnCheckpointBoundary.RoundCompleted,
                    _ => false,
                };
        }
    }
}
