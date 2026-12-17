namespace MyAgents.Core.Environments;

/// <summary>
/// Where <see cref="ExecutionEnvironmentBinding"/> records are kept (RFC 0019 §5.2). Implement it to store bindings in
/// any database; MAC ships in-memory, SQLite and PostgreSQL implementations. The store may differ from the run backend.
/// </summary>
/// <remarks>
/// The store enforces both optimistic concurrency and lease fencing itself, because a worker that lost its lease is not
/// told (RFC 0019 constraint 6). A store must never let a lower fencing token overwrite a binding.
/// </remarks>
public interface IExecutionEnvironmentStore
{
    /// <summary>Returns the binding for <paramref name="bindingKey"/>, or <see langword="null"/> when there is none.</summary>
    ValueTask<ExecutionEnvironmentBinding?> GetAsync(string bindingKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves <paramref name="binding"/> when its <see cref="ExecutionEnvironmentBinding.Version"/> equals the stored
    /// version (<c>0</c> when none is stored) and its <see cref="ExecutionEnvironmentBinding.FencingToken"/> is at least
    /// the stored token. On success the binding is stored at <c>Version + 1</c>.
    /// </summary>
    /// <returns><see langword="false"/> on a version or fencing conflict, in which case nothing is written.</returns>
    ValueTask<bool> TrySaveAsync(ExecutionEnvironmentBinding binding, CancellationToken cancellationToken = default);

    /// <summary>Deletes the binding when its stored version equals <paramref name="expectedVersion"/>.</summary>
    /// <returns><see langword="false"/> when the binding is missing or its version differs.</returns>
    ValueTask<bool> TryDeleteAsync(string bindingKey, long expectedVersion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists bindings whose status is not <see cref="EnvironmentBindingStatus.Released"/>, in the order they were first
    /// saved, at most <paramref name="limit"/>. The reaper walks this list.
    /// </summary>
    IAsyncEnumerable<ExecutionEnvironmentBinding> ListOpenAsync(int limit, CancellationToken cancellationToken = default);
}
