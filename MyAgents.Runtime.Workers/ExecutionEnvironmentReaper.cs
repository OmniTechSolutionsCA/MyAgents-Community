using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyAgents.Core.Environments;
using MyAgents.Core.Execution;

namespace MyAgents.Runtime.Workers;

/// <summary>
/// Reconciles open execution environment bindings against durable run state (RFC 0019 §5.6): releases environments of
/// terminal or unknown runs, finishes interrupted releases, applies the waiting suspend policy when a worker crashed
/// before doing so, and deletes checkpoints no committed agent checkpoint references.
/// </summary>
public sealed partial class ExecutionEnvironmentReaper : BackgroundService
{
    private readonly IExecutionEnvironmentStore _store;
    private readonly Dictionary<string, IExecutionEnvironmentProvider> _providers;
    private readonly IAgentRunBackend _backend;
    private readonly ExecutionEnvironmentOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ExecutionEnvironmentReaper> _logger;

    /// <summary>Creates the reaper over the configured store, providers, and run backend.</summary>
    public ExecutionEnvironmentReaper(
        IExecutionEnvironmentStore store,
        IEnumerable<IExecutionEnvironmentProvider> providers,
        IAgentRunBackend backend,
        IOptions<ExecutionEnvironmentOptions> options,
        ILogger<ExecutionEnvironmentReaper> logger,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentNullException.ThrowIfNull(providers);
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        ArgumentNullException.ThrowIfNull(options);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _options = options.Value;
        _options.Validate();

        var map = new Dictionary<string, IExecutionEnvironmentProvider>(StringComparer.Ordinal);
        foreach (var provider in providers)
        {
            ArgumentNullException.ThrowIfNull(provider);
            ArgumentException.ThrowIfNullOrWhiteSpace(provider.ProviderId);
            map[provider.ProviderId] = provider;
        }
        _providers = map;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.ReaperInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                    return;

                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                LogReaperScanFailed(_logger, exception.GetType().Name);
            }
        }
    }

    /// <summary>Runs one reconciliation pass. Returns the number of bindings acted on.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var acted = 0;
        var open = new List<ExecutionEnvironmentBinding>();
        await foreach (var binding in _store.ListOpenAsync(_options.ReaperBatchSize, cancellationToken).ConfigureAwait(false))
            open.Add(binding);

        foreach (var binding in open)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await ReconcileAsync(binding, cancellationToken).ConfigureAwait(false))
                    acted++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                LogBindingReconcileFailed(_logger, exception.GetType().Name);
            }
        }

        return acted;
    }

    private async ValueTask<bool> ReconcileAsync(ExecutionEnvironmentBinding binding, CancellationToken cancellationToken)
    {
        if (!_providers.TryGetValue(binding.ProviderId, out var provider))
        {
            LogProviderMissing(_logger);
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        var current = binding;

        if (current.Status == EnvironmentBindingStatus.Releasing)
        {
            await FinishReleaseAsync(provider, current, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (current.RetainedUntil is { } retainedUntil && retainedUntil <= now)
        {
            await ReleaseAsync(provider, current, cancellationToken).ConfigureAwait(false);
            return true;
        }

        var run = await _backend.GetAsync(current.BindingKey, cancellationToken).ConfigureAwait(false);
        var isTerminalOrUnknown = run is null || IsTerminal(run.Status);

        if (!isTerminalOrUnknown)
        {
            if (run!.Status == AgentRunStatus.WaitingForInput && current.Status == EnvironmentBindingStatus.Active)
            {
                current = await ApplyWaitingSuspendAsync(provider, current, cancellationToken).ConfigureAwait(false);
            }

            if (run.Status != AgentRunStatus.Leased)
            {
                await DeleteUnreferencedCheckpointsAsync(provider, current, run.CheckpointJson, cancellationToken)
                    .ConfigureAwait(false);
            }
            return false;
        }

        if (run is not null)
        {
            current = await DeleteUnreferencedCheckpointsAsync(provider, current, run.CheckpointJson, cancellationToken)
                .ConfigureAwait(false);
        }

        if (_options.TerminalPolicy == EnvironmentTerminalPolicy.Retain &&
            current.RetainedUntil is { } retainUntil &&
            retainUntil > now)
        {
            return false;
        }

        await ReleaseAsync(provider, current, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async ValueTask<ExecutionEnvironmentBinding> ApplyWaitingSuspendAsync(
        IExecutionEnvironmentProvider provider,
        ExecutionEnvironmentBinding binding,
        CancellationToken cancellationToken)
    {
        if (binding.Handle is null)
            return binding;

        switch (_options.SuspendPolicy)
        {
            case EnvironmentSuspendPolicy.KeepRunning:
                return binding;

            case EnvironmentSuspendPolicy.Suspend:
                if (!provider.Capabilities.HasFlag(EnvironmentCapabilities.Suspend))
                    return binding;
                await provider.SuspendAsync(binding.Handle, cancellationToken).ConfigureAwait(false);
                var suspended = binding with { Status = EnvironmentBindingStatus.Suspended };
                var saved = await TrySaveAsync(suspended, cancellationToken).ConfigureAwait(false);
                return saved.Saved ? saved.Binding : binding;

            case EnvironmentSuspendPolicy.CaptureAndRelease:
                return await ReleaseAsync(provider, binding, cancellationToken).ConfigureAwait(false);

            default:
                return binding;
        }
    }

    private async ValueTask<ExecutionEnvironmentBinding> DeleteUnreferencedCheckpointsAsync(
        IExecutionEnvironmentProvider provider,
        ExecutionEnvironmentBinding binding,
        string? checkpointJson,
        CancellationToken cancellationToken)
    {
        if (binding.Checkpoints.Count == 0)
            return binding;

        var referenced = FindEnvironmentCheckpointId(checkpointJson);
        var toDelete = binding.Checkpoints
            .Where(checkpoint => !string.Equals(checkpoint.Id, referenced, StringComparison.Ordinal))
            .ToArray();
        if (toDelete.Length == 0)
            return binding;

        foreach (var checkpoint in toDelete)
            await provider.DeleteCheckpointAsync(checkpoint, cancellationToken).ConfigureAwait(false);

        var retained = binding.Checkpoints
            .Where(checkpoint => string.Equals(checkpoint.Id, referenced, StringComparison.Ordinal))
            .ToArray();
        var saved = await TrySaveAsync(binding with { Checkpoints = retained }, cancellationToken).ConfigureAwait(false);
        return saved.Saved ? saved.Binding : binding;
    }

    private async ValueTask<ExecutionEnvironmentBinding> ReleaseAsync(
        IExecutionEnvironmentProvider provider,
        ExecutionEnvironmentBinding binding,
        CancellationToken cancellationToken)
    {
        var handle = binding.Handle;
        if (handle is null && provider.Capabilities.HasFlag(EnvironmentCapabilities.LookupByKey))
            handle = await provider.FindAsync(binding.ClientKey, cancellationToken).ConfigureAwait(false);

        if (handle is null)
        {
            if (binding.Status == EnvironmentBindingStatus.Acquiring &&
                !provider.Capabilities.HasFlag(EnvironmentCapabilities.LookupByKey))
            {
                return binding;
            }

            var savedNoHandle = await TrySaveAsync(binding with
            {
                Handle = null,
                Status = EnvironmentBindingStatus.Released,
                RetainedUntil = null,
            }, cancellationToken).ConfigureAwait(false);
            return savedNoHandle.Saved ? savedNoHandle.Binding : binding;
        }

        var releasing = binding with
        {
            Handle = handle,
            Status = EnvironmentBindingStatus.Releasing,
        };
        var marked = await TrySaveAsync(releasing, cancellationToken).ConfigureAwait(false);
        if (!marked.Saved)
            return binding;

        await provider.ReleaseAsync(handle, cancellationToken).ConfigureAwait(false);

        var released = marked.Binding with
        {
            Handle = null,
            Status = EnvironmentBindingStatus.Released,
            RetainedUntil = null,
        };
        var saved = await TrySaveAsync(released, cancellationToken).ConfigureAwait(false);
        return saved.Saved ? saved.Binding : marked.Binding;
    }

    private async ValueTask FinishReleaseAsync(
        IExecutionEnvironmentProvider provider,
        ExecutionEnvironmentBinding binding,
        CancellationToken cancellationToken)
    {
        var handle = binding.Handle;
        if (handle is null && provider.Capabilities.HasFlag(EnvironmentCapabilities.LookupByKey))
            handle = await provider.FindAsync(binding.ClientKey, cancellationToken).ConfigureAwait(false);

        if (handle is not null)
            await provider.ReleaseAsync(handle, cancellationToken).ConfigureAwait(false);

        await TrySaveAsync(binding with
        {
            Handle = null,
            Status = EnvironmentBindingStatus.Released,
            RetainedUntil = null,
        }, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<(bool Saved, ExecutionEnvironmentBinding Binding)> TrySaveAsync(
        ExecutionEnvironmentBinding binding,
        CancellationToken cancellationToken)
    {
        var saved = await _store.TrySaveAsync(binding, cancellationToken).ConfigureAwait(false);
        return saved ? (true, binding with { Version = binding.Version + 1 }) : (false, binding);
    }

    private static bool IsTerminal(AgentRunStatus status)
        => status is AgentRunStatus.Succeeded
            or AgentRunStatus.Failed
            or AgentRunStatus.Cancelled
            or AgentRunStatus.DeadlineExceeded;

    private static string? FindEnvironmentCheckpointId(string? checkpointJson)
    {
        if (string.IsNullOrWhiteSpace(checkpointJson))
            return null;

        try
        {
            using var document = JsonDocument.Parse(checkpointJson);
            return Find(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Find(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, "environmentCheckpointId", StringComparison.OrdinalIgnoreCase) &&
                        property.Value.ValueKind == JsonValueKind.String)
                    {
                        var value = property.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(value))
                            return value;
                    }

                    var nested = Find(property.Value);
                    if (nested is not null)
                        return nested;
                }
                return null;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    var nested = Find(item);
                    if (nested is not null)
                        return nested;
                }
                return null;

            default:
                return null;
        }
    }

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Warning,
        Message = "Execution environment reaper scan failed with {ExceptionType}; the next interval will retry.")]
    private static partial void LogReaperScanFailed(ILogger logger, string exceptionType);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Warning,
        Message = "Execution environment reaper could not reconcile a binding and failed with {ExceptionType}.")]
    private static partial void LogBindingReconcileFailed(ILogger logger, string exceptionType);

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Warning,
        Message = "Execution environment reaper skipped a binding whose provider is not registered on this host.")]
    private static partial void LogProviderMissing(ILogger logger);
}
