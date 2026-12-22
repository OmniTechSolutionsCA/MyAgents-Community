using MyAgents.Core.Environments;

namespace MyAgents.Core.Environments;

/// <summary>
/// In-memory <see cref="IExecutionEnvironmentStore"/> for development, single-process hosts, and deterministic tests.
/// Same precedent as <see cref="MyAgents.Core.Execution.InMemoryRunTraceSink"/>.
/// </summary>
public sealed class InMemoryExecutionEnvironmentStore : IExecutionEnvironmentStore
{
    private readonly object _sync = new();
    private readonly Dictionary<string, StoredBinding> _bindings = new(StringComparer.Ordinal);
    private long _sequence;

    /// <inheritdoc />
    public ValueTask<ExecutionEnvironmentBinding?> GetAsync(
        string bindingKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingKey);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            return ValueTask.FromResult(_bindings.TryGetValue(bindingKey, out var stored) ? Clone(stored.Binding) : null);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> TrySaveAsync(
        ExecutionEnvironmentBinding binding,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentException.ThrowIfNullOrWhiteSpace(binding.BindingKey);
        cancellationToken.ThrowIfCancellationRequested();

        if (binding.Checkpoints is null)
            throw new ArgumentException("The binding checkpoint list is required.", nameof(binding));

        lock (_sync)
        {
            if (_bindings.TryGetValue(binding.BindingKey, out var existing))
            {
                if (binding.Version != existing.Binding.Version)
                    return ValueTask.FromResult(false);
                if (binding.FencingToken < existing.Binding.FencingToken)
                    return ValueTask.FromResult(false);

                _bindings[binding.BindingKey] = new StoredBinding(
                    Clone(binding) with { Version = existing.Binding.Version + 1 },
                    existing.Sequence);
                return ValueTask.FromResult(true);
            }

            if (binding.Version != 0)
                return ValueTask.FromResult(false);

            _bindings[binding.BindingKey] = new StoredBinding(
                Clone(binding) with { Version = 1 },
                ++_sequence);
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> TryDeleteAsync(
        string bindingKey,
        long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingKey);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            if (!_bindings.TryGetValue(bindingKey, out var existing) || existing.Binding.Version != expectedVersion)
                return ValueTask.FromResult(false);

            _bindings.Remove(bindingKey);
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ExecutionEnvironmentBinding> ListOpenAsync(
        int limit,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
            yield break;

        ExecutionEnvironmentBinding[] snapshot;
        lock (_sync)
        {
            snapshot = _bindings.Values
                .Where(static stored => stored.Binding.Status != EnvironmentBindingStatus.Released)
                .OrderBy(static stored => stored.Sequence)
                .Take(limit)
                .Select(static stored => Clone(stored.Binding))
                .ToArray();
        }

        foreach (var binding in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return binding;
            await Task.Yield();
        }
    }

    private static ExecutionEnvironmentBinding Clone(ExecutionEnvironmentBinding binding)
        => binding with { Checkpoints = binding.Checkpoints.ToArray() };

    private sealed record StoredBinding(ExecutionEnvironmentBinding Binding, long Sequence);
}
