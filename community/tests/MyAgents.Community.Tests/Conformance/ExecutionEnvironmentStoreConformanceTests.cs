using MyAgents.Core.Environments;
using NUnit.Framework;

namespace MyAgents.Community.Tests.Conformance;

/// <summary>
/// RFC 0019 §8: one specification of <see cref="IExecutionEnvironmentStore"/>, executed against every store MAC ships,
/// so a user-written store can be checked against the same rules. Covers version conflicts, lease fencing, and the
/// reaper's listing order.
/// </summary>
public abstract class ExecutionEnvironmentStoreConformanceTests
{
    /// <summary>Creates a store over storage that holds no bindings.</summary>
    protected abstract ValueTask<IExecutionEnvironmentStore> CreateStoreAsync();

    /// <summary>Releases what <see cref="CreateStoreAsync"/> allocated.</summary>
    protected virtual ValueTask CleanupAsync() => ValueTask.CompletedTask;

    [TearDown]
    public async Task ConformanceTearDown() => await CleanupAsync().ConfigureAwait(false);

    [Test]
    public async Task An_unknown_binding_is_null()
    {
        var store = await CreateStoreAsync();

        Assert.That(await store.GetAsync("run-missing"), Is.Null);
    }

    [Test]
    public async Task A_new_binding_is_inserted_at_version_one_and_round_trips()
    {
        var store = await CreateStoreAsync();
        var created = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        var binding = Binding("run-1", fencingToken: 3) with
        {
            ScopeKey = "tenant-a",
            Handle = "h-1",
            Status = EnvironmentBindingStatus.Active,
            Checkpoints = [new EnvironmentCheckpointRef("snap-1", "snapshot", created)],
        };

        Assert.That(await store.TrySaveAsync(binding), Is.True);

        var stored = await store.GetAsync("run-1");
        Assert.That(stored, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(stored!.Version, Is.EqualTo(1));
            Assert.That(stored.ScopeKey, Is.EqualTo("tenant-a"));
            Assert.That(stored.ProviderId, Is.EqualTo("fake"));
            Assert.That(stored.ClientKey, Is.EqualTo("run-1:env:3"));
            Assert.That(stored.Handle, Is.EqualTo("h-1"));
            Assert.That(stored.Status, Is.EqualTo(EnvironmentBindingStatus.Active));
            Assert.That(stored.FencingToken, Is.EqualTo(3));
            Assert.That(stored.Checkpoints, Is.EqualTo(binding.Checkpoints));
        });
    }

    [Test]
    public async Task A_second_insert_of_the_same_key_conflicts()
    {
        var store = await CreateStoreAsync();
        Assert.That(await store.TrySaveAsync(Binding("run-1", fencingToken: 1)), Is.True);

        Assert.That(await store.TrySaveAsync(Binding("run-1", fencingToken: 1) with { Handle = "other" }), Is.False);
        Assert.That((await store.GetAsync("run-1"))!.Handle, Is.Null, "the conflicting insert wrote nothing");
    }

    [Test]
    public async Task An_update_at_the_stored_version_succeeds_and_increments_it()
    {
        var store = await CreateStoreAsync();
        await store.TrySaveAsync(Binding("run-1", fencingToken: 1));
        var stored = (await store.GetAsync("run-1"))!;

        Assert.That(await store.TrySaveAsync(stored with { Handle = "h-1", Status = EnvironmentBindingStatus.Active }), Is.True);

        var updated = (await store.GetAsync("run-1"))!;
        Assert.Multiple(() =>
        {
            Assert.That(updated.Version, Is.EqualTo(2));
            Assert.That(updated.Handle, Is.EqualTo("h-1"));
            Assert.That(updated.Status, Is.EqualTo(EnvironmentBindingStatus.Active));
        });
    }

    [Test]
    public async Task An_update_at_a_stale_version_conflicts_and_writes_nothing()
    {
        var store = await CreateStoreAsync();
        await store.TrySaveAsync(Binding("run-1", fencingToken: 1));
        var first = (await store.GetAsync("run-1"))!;
        Assert.That(await store.TrySaveAsync(first with { Handle = "h-1" }), Is.True);

        Assert.That(await store.TrySaveAsync(first with { Handle = "h-stale" }), Is.False);
        Assert.That((await store.GetAsync("run-1"))!.Handle, Is.EqualTo("h-1"));
    }

    [Test]
    public async Task A_lower_fencing_token_never_overwrites_a_newer_owner()
    {
        var store = await CreateStoreAsync();
        await store.TrySaveAsync(Binding("run-1", fencingToken: 1));
        var stale = (await store.GetAsync("run-1"))!;

        // The new owner takes the binding over with its higher lease token.
        Assert.That(await store.TrySaveAsync(stale with { FencingToken = 2, Handle = "h-new" }), Is.True);
        var adopted = (await store.GetAsync("run-1"))!;

        // The stale worker, even at the current version, cannot write with its old token.
        Assert.That(await store.TrySaveAsync(adopted with { FencingToken = 1, Status = EnvironmentBindingStatus.Releasing }), Is.False);

        var stored = (await store.GetAsync("run-1"))!;
        Assert.Multiple(() =>
        {
            Assert.That(stored.FencingToken, Is.EqualTo(2));
            Assert.That(stored.Status, Is.EqualTo(EnvironmentBindingStatus.Acquiring));
            Assert.That(stored.Handle, Is.EqualTo("h-new"));
        });
    }

    [Test]
    public async Task An_equal_fencing_token_is_the_same_owner_and_may_write()
    {
        var store = await CreateStoreAsync();
        await store.TrySaveAsync(Binding("run-1", fencingToken: 5));
        var stored = (await store.GetAsync("run-1"))!;

        Assert.That(await store.TrySaveAsync(stored with { Status = EnvironmentBindingStatus.Suspended }), Is.True);
    }

    [Test]
    public async Task Delete_requires_the_stored_version()
    {
        var store = await CreateStoreAsync();
        await store.TrySaveAsync(Binding("run-1", fencingToken: 1));

        Assert.That(await store.TryDeleteAsync("run-1", expectedVersion: 7), Is.False);
        Assert.That(await store.GetAsync("run-1"), Is.Not.Null);

        Assert.That(await store.TryDeleteAsync("run-1", expectedVersion: 1), Is.True);
        Assert.That(await store.GetAsync("run-1"), Is.Null);
        Assert.That(await store.TryDeleteAsync("run-1", expectedVersion: 1), Is.False, "a missing binding is not deleted");
    }

    [Test]
    public async Task A_deleted_key_can_be_inserted_again()
    {
        var store = await CreateStoreAsync();
        await store.TrySaveAsync(Binding("run-1", fencingToken: 1));
        await store.TryDeleteAsync("run-1", expectedVersion: 1);

        Assert.That(await store.TrySaveAsync(Binding("run-1", fencingToken: 1)), Is.True);
        Assert.That((await store.GetAsync("run-1"))!.Version, Is.EqualTo(1));
    }

    [Test]
    public async Task Open_bindings_are_listed_in_first_saved_order_without_released_ones()
    {
        var store = await CreateStoreAsync();
        foreach (var key in new[] { "run-c", "run-a", "run-b", "run-d" })
            Assert.That(await store.TrySaveAsync(Binding(key, fencingToken: 1)), Is.True);

        // Updating a binding does not move it in the listing.
        var c = (await store.GetAsync("run-c"))!;
        await store.TrySaveAsync(c with { Status = EnvironmentBindingStatus.Active, Handle = "h-c" });
        var b = (await store.GetAsync("run-b"))!;
        await store.TrySaveAsync(b with { Status = EnvironmentBindingStatus.Released });

        var open = await ListAsync(store, limit: 10);

        Assert.That(open.Select(binding => binding.BindingKey), Is.EqualTo(new[] { "run-c", "run-a", "run-d" }));
    }

    [Test]
    public async Task Listing_honours_the_limit()
    {
        var store = await CreateStoreAsync();
        foreach (var key in new[] { "run-1", "run-2", "run-3" })
            await store.TrySaveAsync(Binding(key, fencingToken: 1));

        var open = await ListAsync(store, limit: 2);

        Assert.That(open.Select(binding => binding.BindingKey), Is.EqualTo(new[] { "run-1", "run-2" }));
    }

    [Test]
    public async Task Invalid_arguments_are_rejected()
    {
        var store = await CreateStoreAsync();

        Assert.Multiple(() =>
        {
            Assert.ThrowsAsync<ArgumentException>(async () => await store.GetAsync(" "));
            Assert.ThrowsAsync<ArgumentNullException>(async () => await store.TrySaveAsync(null!));
            Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                async () => await store.TrySaveAsync(Binding("run-1", fencingToken: 1) with { Version = -1 }));
            Assert.ThrowsAsync<ArgumentException>(async () => await store.TryDeleteAsync("", expectedVersion: 1));
            Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await ListAsync(store, limit: 0));
        });
    }

    /// <summary>A binding at version 0 (not yet saved) for the fake provider, in the acquire-intent state.</summary>
    protected static ExecutionEnvironmentBinding Binding(string key, long fencingToken) => new(
        BindingKey: key,
        ScopeKey: null,
        ProviderId: "fake",
        ClientKey: ExecutionEnvironmentBinding.ClientKeyFor(key, fencingToken),
        Handle: null,
        Status: EnvironmentBindingStatus.Acquiring,
        Checkpoints: [],
        FencingToken: fencingToken,
        Version: 0);

    private static async Task<List<ExecutionEnvironmentBinding>> ListAsync(IExecutionEnvironmentStore store, int limit)
    {
        var result = new List<ExecutionEnvironmentBinding>();
        await foreach (var binding in store.ListOpenAsync(limit))
            result.Add(binding);
        return result;
    }
}
