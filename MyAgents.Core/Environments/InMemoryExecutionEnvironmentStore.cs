using System.Runtime.CompilerServices;

namespace MyAgents.Core.Environments;

/// <summary>
/// In-process <see cref="IExecutionEnvironmentStore"/> for development, tests, and single-process hosts (RFC 0019 §5.3).
/// Bindings are lost when the process exits, so it is not durable across restarts.
/// </summary>
public sealed class InMemoryExecutionEnvironmentStore : IExecutionEnvironmentStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _nextSequence;

    /// <inheritdoc />
    public ValueTask<ExecutionEnvironmentBinding?> GetAsync(string bindingKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingKey);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return ValueTask.FromResult(_entries.TryGetValue(bindingKey, out var entry) ? entry.Binding : null);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> TrySaveAsync(ExecutionEnvironmentBinding binding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentException.ThrowIfNullOrWhiteSpace(binding.BindingKey, nameof(binding));
        ArgumentOutOfRangeException.ThrowIfNegative(binding.Version, nameof(binding));
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_entries.TryGetValue(binding.BindingKey, out var existing))
            {
                if (binding.Version != 0)
                    return ValueTask.FromResult(false);

                _entries[binding.BindingKey] = new Entry(Store(binding), _nextSequence++);
                return ValueTask.FromResult(true);
            }

            if (existing.Binding.Version != binding.Version || binding.FencingToken < existing.Binding.FencingToken)
                return ValueTask.FromResult(false);

            _entries[binding.BindingKey] = existing with { Binding = Store(binding) };
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> TryDeleteAsync(string bindingKey, long expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingKey);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_entries.TryGetValue(bindingKey, out var existing) || existing.Binding.Version != expectedVersion)
                return ValueTask.FromResult(false);

            _entries.Remove(bindingKey);
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ExecutionEnvironmentBinding> ListOpenAsync(
        int limit,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        cancellationToken.ThrowIfCancellationRequested();

        ExecutionEnvironmentBinding[] open;
        lock (_gate)
        {
            open = _entries.Values
                .Where(static entry => entry.Binding.Status != EnvironmentBindingStatus.Released)
                .OrderBy(static entry => entry.Sequence)
                .Take(limit)
                .Select(static entry => entry.Binding)
                .ToArray();
        }

        foreach (var binding in open)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return binding;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    // The checkpoint list is copied so a caller mutating the list it passed in cannot change what is stored.
    private static ExecutionEnvironmentBinding Store(ExecutionEnvironmentBinding binding) =>
        binding with { Checkpoints = binding.Checkpoints.ToArray(), Version = binding.Version + 1 };

    private sealed record Entry(ExecutionEnvironmentBinding Binding, long Sequence);
}
