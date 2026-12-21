using MyAgents.Core.Environments;
using NUnit.Framework;

namespace MyAgents.Community.Tests.Conformance;

/// <summary>
/// RFC 0019 §8: one store contract executed against every <see cref="IExecutionEnvironmentStore"/> so optimistic
/// concurrency, fencing, and open-binding ordering cannot drift between implementations.
/// </summary>
public abstract class ExecutionEnvironmentStoreConformanceTests
{
    private readonly List<IExecutionEnvironmentStore> _stores = [];

    protected abstract ValueTask<IExecutionEnvironmentStore> CreateStoreAsync();

    protected virtual ValueTask ResetStoreAsync() => ValueTask.CompletedTask;

    protected virtual ValueTask CleanupStoreAsync() => ValueTask.CompletedTask;

    [SetUp]
    public async Task ConformanceSetUp() => await ResetStoreAsync().ConfigureAwait(false);

    [TearDown]
    public async Task ConformanceTearDown()
    {
        foreach (var store in _stores)
        {
            if (store is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else if (store is IDisposable disposable)
                disposable.Dispose();
        }

        _stores.Clear();
        await CleanupStoreAsync().ConfigureAwait(false);
    }

    protected async ValueTask<IExecutionEnvironmentStore> StoreAsync()
    {
        var store = await CreateStoreAsync().ConfigureAwait(false);
        _stores.Add(store);
        return store;
    }

    protected static ExecutionEnvironmentBinding Binding(
        string key,
        long version = 0,
        long fencingToken = 1,
        EnvironmentBindingStatus status = EnvironmentBindingStatus.Active,
        string? handle = null,
        IReadOnlyList<EnvironmentCheckpointRef>? checkpoints = null)
        => new(
            BindingKey: key,
            ScopeKey: "scope-1",
            ProviderId: "fake",
            ClientKey: $"{key}:env",
            Handle: handle,
            Status: status,
            Checkpoints: checkpoints ?? Array.Empty<EnvironmentCheckpointRef>(),
            FencingToken: fencingToken,
            Version: version);

    [Test]
    public async Task Missing_binding_returns_null()
    {
        var store = await StoreAsync();
        Assert.That(await store.GetAsync("missing"), Is.Null);
    }

    [Test]
    public async Task Insert_roundtrips_all_fields_and_starts_at_version_one()
    {
        var store = await StoreAsync();
        var retainedUntil = DateTimeOffset.Parse("2026-06-01T12:00:00Z");
        var checkpoints = new[]
        {
            new EnvironmentCheckpointRef("cp-1", "snapshot", DateTimeOffset.Parse("2026-06-01T10:00:00Z")),
            new EnvironmentCheckpointRef("cp-2", "snapshot", DateTimeOffset.Parse("2026-06-01T11:00:00Z")),
        };
        var binding = Binding("run-1", handle: "h-1", status: EnvironmentBindingStatus.Suspended,
            checkpoints: checkpoints, fencingToken: 7) with { RetainedUntil = retainedUntil };

        Assert.That(await store.TrySaveAsync(binding), Is.True);

        var stored = await store.GetAsync("run-1");
        Assert.That(stored, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(stored!.BindingKey, Is.EqualTo("run-1"));
            Assert.That(stored.ScopeKey, Is.EqualTo("scope-1"));
            Assert.That(stored.ProviderId, Is.EqualTo("fake"));
            Assert.That(stored.ClientKey, Is.EqualTo("run-1:env"));
            Assert.That(stored.Handle, Is.EqualTo("h-1"));
            Assert.That(stored.Status, Is.EqualTo(EnvironmentBindingStatus.Suspended));
            Assert.That(stored.Checkpoints.Select(c => c.Id), Is.EqualTo(new[] { "cp-1", "cp-2" }));
            Assert.That(stored.Checkpoints[0].Kind, Is.EqualTo("snapshot"));
            Assert.That(stored.Checkpoints[0].CreatedAt, Is.EqualTo(checkpoints[0].CreatedAt));
            Assert.That(stored.FencingToken, Is.EqualTo(7));
            Assert.That(stored.Version, Is.EqualTo(1));
            Assert.That(stored.RetainedUntil, Is.EqualTo(retainedUntil));
        });
    }

    [Test]
    public async Task Update_requires_matching_version_and_increments_it()
    {
        var store = await StoreAsync();
        await store.TrySaveAsync(Binding("run-2", handle: "h-1"));
        var current = (await store.GetAsync("run-2"))!;

        Assert.That(await store.TrySaveAsync(current with { Handle = "h-2", Status = EnvironmentBindingStatus.Suspended }), Is.True);
        var updated = (await store.GetAsync("run-2"))!;
        Assert.Multiple(() =>
        {
            Assert.That(updated.Handle, Is.EqualTo("h-2"));
            Assert.That(updated.Status, Is.EqualTo(EnvironmentBindingStatus.Suspended));
            Assert.That(updated.Version, Is.EqualTo(current.Version + 1));
        });

        Assert.That(await store.TrySaveAsync(current with { Handle = "stale" }), Is.False);
        Assert.That((await store.GetAsync("run-2"))!.Handle, Is.EqualTo("h-2"));
    }

    [Test]
    public async Task Insert_conflicts_when_key_already_exists()
    {
        var store = await StoreAsync();
        Assert.That(await store.TrySaveAsync(Binding("run-3", handle: "h-1")), Is.True);
        Assert.That(await store.TrySaveAsync(Binding("run-3", handle: "h-2")), Is.False);
        Assert.That((await store.GetAsync("run-3"))!.Handle, Is.EqualTo("h-1"));
    }

    [Test]
    public async Task Lower_fencing_token_cannot_overwrite_and_equal_token_can()
    {
        var store = await StoreAsync();
        await store.TrySaveAsync(Binding("run-4", handle: "h-1", fencingToken: 5));
        var current = (await store.GetAsync("run-4"))!;

        Assert.That(await store.TrySaveAsync(current with { Handle = "stale", FencingToken = 4 }), Is.False);
        Assert.That((await store.GetAsync("run-4"))!.Handle, Is.EqualTo("h-1"));

        Assert.That(await store.TrySaveAsync(current with { Handle = "same-owner", FencingToken = 5 }), Is.True);
        Assert.That((await store.GetAsync("run-4"))!.Handle, Is.EqualTo("same-owner"));

        var sameOwner = (await store.GetAsync("run-4"))!;
        Assert.That(await store.TrySaveAsync(sameOwner with { Handle = "new-owner", FencingToken = 6 }), Is.True);
        var newOwner = (await store.GetAsync("run-4"))!;
        Assert.Multiple(() =>
        {
            Assert.That(newOwner.Handle, Is.EqualTo("new-owner"));
            Assert.That(newOwner.FencingToken, Is.EqualTo(6));
        });
    }

    [Test]
    public async Task Concurrent_updates_have_one_winner_and_the_loser_does_not_overwrite()
    {
        var store = await StoreAsync();
        await store.TrySaveAsync(Binding("run-race", handle: "initial"));
        var current = (await store.GetAsync("run-race"))!;

        var results = await Task.WhenAll(
            Task.Run(async () => (Handle: "left", Saved: await store.TrySaveAsync(current with { Handle = "left" }))),
            Task.Run(async () => (Handle: "right", Saved: await store.TrySaveAsync(current with { Handle = "right" }))));

        var winner = results.Single(result => result.Saved);
        var stored = (await store.GetAsync("run-race"))!;
        Assert.Multiple(() =>
        {
            Assert.That(results.Count(result => result.Saved), Is.EqualTo(1));
            Assert.That(stored.Handle, Is.EqualTo(winner.Handle));
            Assert.That(stored.Version, Is.EqualTo(current.Version + 1));
        });
    }

    [Test]
    public async Task Delete_requires_expected_version()
    {
        var store = await StoreAsync();
        await store.TrySaveAsync(Binding("run-5", handle: "h-1"));
        var current = (await store.GetAsync("run-5"))!;

        Assert.That(await store.TryDeleteAsync("run-5", current.Version + 1), Is.False);
        Assert.That(await store.GetAsync("run-5"), Is.Not.Null);
        Assert.That(await store.TryDeleteAsync("run-5", current.Version), Is.True);
        Assert.That(await store.GetAsync("run-5"), Is.Null);
        Assert.That(await store.TryDeleteAsync("run-5", current.Version), Is.False);
    }

    [Test]
    public async Task List_open_orders_oldest_first_skips_released_and_respects_limit()
    {
        var store = await StoreAsync();
        await store.TrySaveAsync(Binding("run-a", status: EnvironmentBindingStatus.Active));
        await store.TrySaveAsync(Binding("run-b", status: EnvironmentBindingStatus.Suspended));
        await store.TrySaveAsync(Binding("run-c", status: EnvironmentBindingStatus.Acquiring));
        await store.TrySaveAsync(Binding("run-d", status: EnvironmentBindingStatus.Released));

        var open = new List<ExecutionEnvironmentBinding>();
        await foreach (var binding in store.ListOpenAsync(10))
            open.Add(binding);
        Assert.That(open.Select(b => b.BindingKey), Is.EqualTo(new[] { "run-a", "run-b", "run-c" }));

        var limited = new List<ExecutionEnvironmentBinding>();
        await foreach (var binding in store.ListOpenAsync(2))
            limited.Add(binding);
        Assert.That(limited.Select(b => b.BindingKey), Is.EqualTo(new[] { "run-a", "run-b" }));

        var none = new List<ExecutionEnvironmentBinding>();
        await foreach (var binding in store.ListOpenAsync(0))
            none.Add(binding);
        Assert.That(none, Is.Empty);
    }
}
