using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MyAgents.Core;
using MyAgents.Core.Environments;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class ExecutionEnvironmentEdgeTests
{
    private static ExecutionEnvironmentOptions Options(
        FakeExecutionEnvironmentProvider provider,
        Action<ExecutionEnvironmentOptions>? configure = null)
    {
        var options = new ExecutionEnvironmentOptions
        {
            Spec = new EnvironmentSpec(provider.ProviderId, "test-template"),
        };
        configure?.Invoke(options);
        return options;
    }

    private static ExecutionEnvironmentCoordinator Coordinator(
        IExecutionEnvironmentStore store,
        FakeExecutionEnvironmentProvider provider,
        ExecutionEnvironmentOptions? options = null)
        => new(store, new[] { provider }, Microsoft.Extensions.Options.Options.Create(options ?? Options(provider)));

    private static ExecutionEnvironmentReaper Reaper(
        IExecutionEnvironmentStore store,
        FakeExecutionEnvironmentProvider provider,
        IAgentRunBackend backend,
        ExecutionEnvironmentOptions options)
        => new(
            store,
            new[] { provider },
            backend,
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<ExecutionEnvironmentReaper>.Instance);

    private static AgentRunLease Lease(
        string runId,
        long fencingToken = 1,
        string? scopeKey = "scope-1",
        string? checkpointJson = null)
        => new(
            runId,
            new AgentRunRequest("test", "{}", ScopeKey: scopeKey),
            "worker-1",
            $"lease-{fencingToken}",
            fencingToken,
            1,
            0,
            DateTimeOffset.UtcNow.AddMinutes(5),
            checkpointJson);

    private static IEnvironmentRuntimeSession Session(
        ExecutionEnvironmentCoordinator coordinator,
        string runId,
        long fencingToken = 1,
        string? checkpointJson = null)
        => (IEnvironmentRuntimeSession)coordinator.CreateEnvironment(Lease(runId, fencingToken, checkpointJson: checkpointJson));

    private static AgentTurnCheckpoint Checkpoint(AgentTurnCheckpointBoundary boundary)
        => new(Version: 2, CompletedRounds: 1, Transcript: [new AgentTurnCheckpointMessage("user", "hi")])
        {
            Boundary = boundary,
        };

    private sealed class RecordingSink : ITurnCheckpointSink
    {
        public List<AgentTurnCheckpoint> Checkpoints { get; } = [];

        public ValueTask SaveAsync(AgentTurnCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            Checkpoints.Add(checkpoint);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestStore : IExecutionEnvironmentStore
    {
        private readonly InMemoryExecutionEnvironmentStore _inner = new();

        public ValueTask<ExecutionEnvironmentBinding?> GetAsync(string bindingKey, CancellationToken cancellationToken = default)
            => _inner.GetAsync(bindingKey, cancellationToken);

        public ValueTask<bool> TrySaveAsync(ExecutionEnvironmentBinding binding, CancellationToken cancellationToken = default)
            => _inner.TrySaveAsync(binding, cancellationToken);

        public ValueTask<bool> TryDeleteAsync(string bindingKey, long expectedVersion, CancellationToken cancellationToken = default)
            => _inner.TryDeleteAsync(bindingKey, expectedVersion, cancellationToken);

        public IAsyncEnumerable<ExecutionEnvironmentBinding> ListOpenAsync(int limit, CancellationToken cancellationToken = default)
            => _inner.ListOpenAsync(limit, cancellationToken);
    }

    [TestCase(EnvironmentCapturePolicy.EveryRound, true)]
    [TestCase(EnvironmentCapturePolicy.OnSuspend, false)]
    public async Task ToolIntent_inherits_last_capture_only_under_every_round(
        EnvironmentCapturePolicy capturePolicy,
        bool expectInheritedReference)
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = Options(provider, o => o.CapturePolicy = capturePolicy);
        var coordinator = Coordinator(store, provider, options);
        using var session = Session(coordinator, $"run-intent-{capturePolicy}");
        await session.GetHandleAsync();
        var captured = new RecordingSink();
        await session.DecorateCheckpointSink(captured).SaveAsync(Checkpoint(AgentTurnCheckpointBoundary.RoundCompleted));
        var capturedId = captured.Checkpoints.Single().EnvironmentCheckpointId;
        var intent = new RecordingSink();

        await session.DecorateCheckpointSink(intent).SaveAsync(Checkpoint(AgentTurnCheckpointBoundary.ToolIntent));

        var persisted = intent.Checkpoints.Single();
        Assert.Multiple(() =>
        {
            Assert.That(capturedId is not null, Is.EqualTo(expectInheritedReference));
            Assert.That(persisted.EnvironmentCheckpointId, Is.EqualTo(expectInheritedReference ? capturedId : null));
            Assert.That(persisted.Version, Is.EqualTo(expectInheritedReference ? 3 : 2));
            Assert.That(provider.Calls.Count(call => call.Operation == "Capture"),
                Is.EqualTo(expectInheritedReference ? 1 : 0));
        });
    }

    [Test]
    public async Task Reaper_closes_acquiring_binding_when_lookup_confirms_nothing_exists()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = Options(provider);
        var backend = new InMemoryAgentRunBackend();
        await store.TrySaveAsync(new ExecutionEnvironmentBinding(
            "run-acquiring-dead", "scope-1", provider.ProviderId, "run-acquiring-dead:env", null,
            EnvironmentBindingStatus.Acquiring, [], 1, 0));

        await Reaper(store, provider, backend, options).RunOnceAsync();

        var binding = await store.GetAsync("run-acquiring-dead");
        Assert.Multiple(() =>
        {
            Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
            Assert.That(binding.Handle, Is.Null);
            Assert.That(provider.Calls.Any(call => call.Operation == "Find"), Is.True);
            Assert.That(provider.Calls.Any(call => call.Operation == "Release"), Is.False);
        });
    }

    [Test]
    public async Task Reaper_finishes_interrupted_releasing_binding_and_retries_transient_failure()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = Options(provider);
        var backend = new InMemoryAgentRunBackend();
        var spec = new EnvironmentSpec(provider.ProviderId, "test-template");
        var handle = await provider.AcquireAsync(spec, "run-releasing:env", from: null);
        var binding = new ExecutionEnvironmentBinding(
            "run-releasing", "scope-1", provider.ProviderId, "run-releasing:env", handle,
            EnvironmentBindingStatus.Active, [], 1, 0);
        Assert.That(await store.TrySaveAsync(binding), Is.True);
        var current = (await store.GetAsync("run-releasing"))!;
        Assert.That(await store.TrySaveAsync(current with { Status = EnvironmentBindingStatus.Releasing }), Is.True);
        provider.FailNext("Release", new IOException("transient release failure"));
        var reaper = Reaper(store, provider, backend, options);

        await reaper.RunOnceAsync();

        var afterFailure = await store.GetAsync("run-releasing");
        var probeAfterFailure = await provider.ProbeAsync(handle);
        Assert.Multiple(() =>
        {
            Assert.That(afterFailure!.Status, Is.EqualTo(EnvironmentBindingStatus.Releasing));
            Assert.That(provider.Calls.Count(call => call.Operation == "Release"), Is.EqualTo(1));
            Assert.That(probeAfterFailure, Is.EqualTo(EnvironmentProbe.Running));
        });

        await reaper.RunOnceAsync();

        var afterRetry = await store.GetAsync("run-releasing");
        Assert.Multiple(() =>
        {
            Assert.That(afterRetry!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
            Assert.That(afterRetry.Handle, Is.Null);
            Assert.That(provider.Calls.Count(call => call.Operation == "Release"), Is.EqualTo(2));
            Assert.That(provider.LiveHandles, Is.Empty);
        });
    }

    [Test]
    public async Task Reaper_releases_unknown_run_binding_with_live_handle()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = Options(provider);
        var backend = new InMemoryAgentRunBackend();
        var handle = await provider.AcquireAsync(new EnvironmentSpec(provider.ProviderId, "test-template"), "run-unknown:env", from: null);
        await store.TrySaveAsync(new ExecutionEnvironmentBinding(
            "run-unknown", "scope-1", provider.ProviderId, "run-unknown:env", handle,
            EnvironmentBindingStatus.Active, [], 1, 0));

        await Reaper(store, provider, backend, options).RunOnceAsync();

        var binding = await store.GetAsync("run-unknown");
        Assert.Multiple(() =>
        {
            Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
            Assert.That(provider.LiveHandles, Is.Empty);
            Assert.That(provider.Calls.Any(call => call.Operation == "Release" && call.Handle == handle), Is.True);
        });
    }

    [Test]
    public async Task Reaper_skips_missing_provider_and_continues_batch()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = Options(provider);
        var backend = new InMemoryAgentRunBackend();
        await store.TrySaveAsync(new ExecutionEnvironmentBinding(
            "run-missing-provider", "scope-1", "ghost", "run-missing-provider:env", "h-ghost",
            EnvironmentBindingStatus.Active, [], 1, 0));
        var handle = await provider.AcquireAsync(new EnvironmentSpec(provider.ProviderId, "test-template"), "run-valid:env", from: null);
        await store.TrySaveAsync(new ExecutionEnvironmentBinding(
            "run-valid", "scope-1", provider.ProviderId, "run-valid:env", handle,
            EnvironmentBindingStatus.Active, [], 1, 0));

        await Reaper(store, provider, backend, options).RunOnceAsync();

        var missing = await store.GetAsync("run-missing-provider");
        var valid = await store.GetAsync("run-valid");
        Assert.Multiple(() =>
        {
            Assert.That(missing!.Status, Is.EqualTo(EnvironmentBindingStatus.Active));
            Assert.That(valid!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
        });
    }

    [Test]
    public async Task Reaper_respects_batch_limit_across_scans()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = Options(provider, static o => o.ReaperBatchSize = 1);
        var backend = new InMemoryAgentRunBackend();
        var spec = new EnvironmentSpec(provider.ProviderId, "test-template");
        var handleA = await provider.AcquireAsync(spec, "batch-a:env", from: null);
        var handleB = await provider.AcquireAsync(spec, "batch-b:env", from: null);
        await store.TrySaveAsync(new ExecutionEnvironmentBinding(
            "batch-a", "scope-1", provider.ProviderId, "batch-a:env", handleA,
            EnvironmentBindingStatus.Active, [], 1, 0));
        await store.TrySaveAsync(new ExecutionEnvironmentBinding(
            "batch-b", "scope-1", provider.ProviderId, "batch-b:env", handleB,
            EnvironmentBindingStatus.Active, [], 1, 0));
        var reaper = Reaper(store, provider, backend, options);

        await reaper.RunOnceAsync();

        var statusA = (await store.GetAsync("batch-a"))!.Status;
        var statusB = (await store.GetAsync("batch-b"))!.Status;
        Assert.Multiple(() =>
        {
            Assert.That(statusA, Is.EqualTo(EnvironmentBindingStatus.Released));
            Assert.That(statusB, Is.EqualTo(EnvironmentBindingStatus.Active));
        });

        await reaper.RunOnceAsync();
        Assert.That((await store.GetAsync("batch-b"))!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
    }

    [TestCase(EnvironmentSuspendPolicy.Suspend)]
    [TestCase(EnvironmentSuspendPolicy.CaptureAndRelease)]
    [TestCase(EnvironmentSuspendPolicy.KeepRunning)]
    public async Task Reaper_recovers_waiting_run_when_worker_crashed_before_suspend_policy(
        EnvironmentSuspendPolicy policy)
    {
        var backend = new InMemoryAgentRunBackend();
        var submission = await backend.SubmitAsync(new AgentRunRequest("test", "{}"));
        var lease = (await backend.ClaimAsync("worker-1", TimeSpan.FromMinutes(5)))!;
        Assert.That(await backend.WaitForInputAsync(lease, "{}", "input"), Is.True);
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = Options(provider, o => o.SuspendPolicy = policy);
        var coordinator = Coordinator(store, provider, options);
        string handle;
        using (var session = Session(coordinator, submission.RunId, lease.FencingToken))
            handle = await session.GetHandleAsync();

        await Reaper(store, provider, backend, options).RunOnceAsync();

        var binding = await store.GetAsync(submission.RunId);
        var probe = await provider.ProbeAsync(handle);
        Assert.Multiple(() =>
        {
            switch (policy)
            {
                case EnvironmentSuspendPolicy.Suspend:
                    Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Suspended));
                    Assert.That(probe, Is.EqualTo(EnvironmentProbe.Suspended));
                    Assert.That(provider.Calls.Any(call => call.Operation == "Release"), Is.False);
                    break;
                case EnvironmentSuspendPolicy.CaptureAndRelease:
                    Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
                    Assert.That(provider.LiveHandles, Is.Empty);
                    break;
                case EnvironmentSuspendPolicy.KeepRunning:
                    Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Active));
                    Assert.That(probe, Is.EqualTo(EnvironmentProbe.Running));
                    Assert.That(provider.Calls.Any(call => call.Operation is "Suspend" or "Release"), Is.False);
                    break;
            }
        });
        Assert.That((await backend.GetAsync(submission.RunId))!.Status, Is.EqualTo(AgentRunStatus.WaitingForInput));
    }

    [Test]
    public async Task Reaper_deletes_unreferenced_checkpoints_for_waiting_run()
    {
        var backend = new InMemoryAgentRunBackend();
        var submission = await backend.SubmitAsync(new AgentRunRequest("test", "{}"));
        var lease = (await backend.ClaimAsync("worker-1", TimeSpan.FromMinutes(5)))!;
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = Options(provider, static o => o.SuspendPolicy = EnvironmentSuspendPolicy.KeepRunning);
        var coordinator = Coordinator(store, provider, options);
        string handle;
        using (var session = Session(coordinator, submission.RunId, lease.FencingToken))
            handle = await session.GetHandleAsync();
        var older = await provider.CaptureAsync(handle, "older");
        var newer = await provider.CaptureAsync(handle, "newer");
        var binding = (await store.GetAsync(submission.RunId))!;
        Assert.That(await store.TrySaveAsync(binding with { Checkpoints = new[] { older, newer } }), Is.True);
        Assert.That(await backend.WaitForInputAsync(
            lease, $"{{\"environmentCheckpointId\":\"{older.Id}\"}}", "input"), Is.True);

        await Reaper(store, provider, backend, options).RunOnceAsync();

        var cleaned = await store.GetAsync(submission.RunId);
        Assert.Multiple(() =>
        {
            Assert.That(cleaned!.Checkpoints.Select(checkpoint => checkpoint.Id), Is.EqualTo(new[] { older.Id }));
            Assert.That(provider.IsCheckpointAvailable(older.Id), Is.True);
            Assert.That(provider.IsCheckpointAvailable(newer.Id), Is.False);
        });
    }

    [TestCase(EnvironmentCapturePolicy.EveryRound, AgentTurnCheckpointBoundary.RoundCompleted)]
    [TestCase(EnvironmentCapturePolicy.OnSuspend, AgentTurnCheckpointBoundary.ApprovalSuspended)]
    public async Task Provider_without_capture_capability_commits_checkpoint_without_environment_ref(
        EnvironmentCapturePolicy capturePolicy,
        AgentTurnCheckpointBoundary boundary)
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider(capabilities: EnvironmentCapabilities.Suspend);
        var options = Options(provider, o => o.CapturePolicy = capturePolicy);
        var coordinator = Coordinator(store, provider, options);
        using var session = Session(coordinator, "run-no-capture");
        await session.GetHandleAsync();
        var inner = new RecordingSink();

        await session.DecorateCheckpointSink(inner).SaveAsync(Checkpoint(boundary));

        var binding = await store.GetAsync("run-no-capture");
        Assert.Multiple(() =>
        {
            Assert.That(provider.Calls.Any(call => call.Operation == "Capture"), Is.False);
            Assert.That(inner.Checkpoints.Single().EnvironmentCheckpointId, Is.Null);
            Assert.That(binding!.Checkpoints, Is.Empty);
        });
    }

    [Test]
    public async Task Provider_without_suspend_capability_keeps_environment_running_under_suspend_policy()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider(capabilities: EnvironmentCapabilities.Capture);
        var options = Options(provider, static o => o.SuspendPolicy = EnvironmentSuspendPolicy.Suspend);
        var coordinator = Coordinator(store, provider, options);
        using var session = Session(coordinator, "run-no-suspend");
        var handle = await session.GetHandleAsync();

        await session.ApplySuspendPolicyAsync();

        var binding = await store.GetAsync("run-no-suspend");
        Assert.Multiple(() =>
        {
            Assert.That(provider.Calls.Any(call => call.Operation == "Suspend"), Is.False);
            Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Active));
            Assert.That(provider.LiveHandles, Does.Contain(handle));
        });
    }

    [Test]
    public async Task Restore_without_restore_in_place_acquires_from_capture_and_releases_old_environment()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider(
            capabilities: EnvironmentCapabilities.Capture | EnvironmentCapabilities.LookupByKey);
        var options = Options(provider, static o => o.CapturePolicy = EnvironmentCapturePolicy.EveryRound);
        var coordinator = Coordinator(store, provider, options);
        string firstHandle;
        string checkpointId;
        using (var first = Session(coordinator, "run-replace", 1))
        {
            firstHandle = await first.GetHandleAsync();
            provider.SetState(firstHandle, "captured-state");
            var inner = new RecordingSink();
            await first.DecorateCheckpointSink(inner).SaveAsync(Checkpoint(AgentTurnCheckpointBoundary.RoundCompleted));
            checkpointId = inner.Checkpoints.Single().EnvironmentCheckpointId!;
            provider.SetState(firstHandle, "dirty-state");
        }

        string restoredHandle;
        using (var second = Session(coordinator, "run-replace", 2))
        {
            await second.PrepareResumeAsync(checkpointId);
            restoredHandle = await second.GetHandleAsync();
            var binding = await store.GetAsync("run-replace");
            Assert.Multiple(() =>
            {
                Assert.That(restoredHandle, Is.Not.EqualTo(firstHandle));
                Assert.That(provider.GetState(restoredHandle), Is.EqualTo("captured-state"));
                Assert.That(provider.Calls.Any(call => call.Operation == "Release" && call.Handle == firstHandle), Is.True);
                Assert.That(provider.LiveHandles, Is.EqualTo(new[] { restoredHandle }));
                Assert.That(provider.Calls.Any(call => call.Operation == "Restore"), Is.False);
                Assert.That(binding!.Handle, Is.EqualTo(restoredHandle));
                Assert.That(binding.Status, Is.EqualTo(EnvironmentBindingStatus.Active));
                Assert.That(binding.Checkpoints.Select(checkpoint => checkpoint.Id), Is.EqualTo(new[] { checkpointId }));
            });
        }
    }

    [Test]
    public async Task Provider_without_lookup_acquires_fresh_when_live_handle_is_gone()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider(
            capabilities: EnvironmentCapabilities.Capture | EnvironmentCapabilities.RestoreInPlace);
        var coordinator = Coordinator(store, provider);
        string firstHandle;
        using (var first = Session(coordinator, "run-lost-handle", 1))
        {
            firstHandle = await first.GetHandleAsync();
            await provider.ReleaseAsync(firstHandle);
        }

        string replacement;
        using (var resumed = Session(coordinator, "run-lost-handle", 2))
        {
            await resumed.PrepareResumeAsync(null);
            replacement = await resumed.GetHandleAsync();
        }

        var binding = await store.GetAsync("run-lost-handle");
        Assert.Multiple(() =>
        {
            Assert.That(replacement, Is.Not.EqualTo(firstHandle));
            Assert.That(provider.LiveHandles, Is.EqualTo(new[] { replacement }));
            Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Active));
            Assert.That(binding.Handle, Is.EqualTo(replacement));
        });
    }

    [Test]
    public async Task Unknown_provider_and_duplicate_provider_registrations_fail_clearly()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        await store.TrySaveAsync(new ExecutionEnvironmentBinding(
            "run-ghost", "scope-1", "ghost", "run-ghost:env", "h",
            EnvironmentBindingStatus.Active, [], 1, 0));
        var coordinator = Coordinator(store, provider);
        using var session = Session(coordinator, "run-ghost");

        var unknown = Assert.CatchAsync<InvalidOperationException>(async () => await session.PrepareResumeAsync(null));
        Assert.Multiple(() =>
        {
            Assert.That(unknown!.Message, Does.Contain("ghost"));
            Assert.That(provider.Calls, Is.Empty);
        });

        var duplicate = Assert.Throws<InvalidOperationException>(() => new ExecutionEnvironmentCoordinator(
            store,
            new[] { provider, new FakeExecutionEnvironmentProvider() },
            Microsoft.Extensions.Options.Options.Create(Options(provider))));
        Assert.That(duplicate!.Message, Does.Contain("fake"));
    }

    [Test]
    public void Options_validation_rejects_invalid_values()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();

        Assert.Throws<ArgumentOutOfRangeException>(() => Coordinator(store, provider,
            Options(provider, static o => o.RetainedDuration = TimeSpan.Zero)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Coordinator(store, provider,
            Options(provider, static o => o.ReaperInterval = TimeSpan.Zero)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Coordinator(store, provider,
            Options(provider, static o => o.ReaperBatchSize = 0)));
        Assert.Throws<ArgumentException>(() => Coordinator(store, provider,
            Options(provider, static o => o.Spec = new EnvironmentSpec(" ", "template"))));
        Assert.That(store.GetAsync("never").AsTask().IsCompleted, Is.True);
    }

    [Test]
    public async Task AddExecutionEnvironments_registers_generic_store_builder_properties_and_default_spec()
    {
        var provider = new FakeExecutionEnvironmentProvider();
        var services = new ServiceCollection();
        services.AddExecutionEnvironments(env =>
        {
            env.UseStore<TestStore>();
            env.AddProvider(provider);
            env.CapturePolicy = EnvironmentCapturePolicy.EveryRound;
            env.SuspendPolicy = EnvironmentSuspendPolicy.KeepRunning;
            env.TerminalPolicy = EnvironmentTerminalPolicy.CaptureThenRelease;
            env.RetainedDuration = TimeSpan.FromMinutes(5);
            env.MinimumIsolationForCommands = EnvironmentIsolation.Process;
            env.AllowUnisolatedCommands = true;
        });
        await using var servicesProvider = services.BuildServiceProvider();
        var store = servicesProvider.GetRequiredService<IExecutionEnvironmentStore>();
        var options = servicesProvider.GetRequiredService<IOptions<ExecutionEnvironmentOptions>>().Value;
        var coordinator = servicesProvider.GetRequiredService<ExecutionEnvironmentCoordinator>();

        using var session = Session(coordinator, "run-di-default");
        var handle = await session.GetHandleAsync();
        var storedBinding = await store.GetAsync("run-di-default");

        Assert.Multiple(() =>
        {
            Assert.That(store, Is.InstanceOf<TestStore>());
            Assert.That(options.CapturePolicy, Is.EqualTo(EnvironmentCapturePolicy.EveryRound));
            Assert.That(options.SuspendPolicy, Is.EqualTo(EnvironmentSuspendPolicy.KeepRunning));
            Assert.That(options.TerminalPolicy, Is.EqualTo(EnvironmentTerminalPolicy.CaptureThenRelease));
            Assert.That(options.MinimumIsolationForCommands, Is.EqualTo(EnvironmentIsolation.Process));
            Assert.That(options.AllowUnisolatedCommands, Is.True);
            Assert.That(options.DefaultTemplate, Is.EqualTo("default"));
            Assert.That(handle, Is.Not.Null);
            Assert.That(storedBinding, Is.Not.Null);
        });
    }

    [Test]
    public async Task Multiple_providers_without_spec_fail_when_environment_is_requested()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var first = new FakeExecutionEnvironmentProvider("first");
        var second = new FakeExecutionEnvironmentProvider("second");
        var options = new ExecutionEnvironmentOptions();
        var coordinator = new ExecutionEnvironmentCoordinator(
            store,
            new IExecutionEnvironmentProvider[] { first, second },
            Microsoft.Extensions.Options.Options.Create(options));
        using var session = Session(coordinator, "run-no-spec");

        var exception = Assert.CatchAsync<InvalidOperationException>(async () => await session.GetHandleAsync());
        Assert.Multiple(() =>
        {
            Assert.That(exception!.Message, Does.Contain("spec"));
            Assert.That(first.Calls, Is.Empty);
            Assert.That(second.Calls, Is.Empty);
        });
    }

    [Test]
    public void Environment_context_nested_push_restores_previous_and_null_on_exception()
    {
        var first = new FakeExecutionEnvironment("first");
        var second = new FakeExecutionEnvironment("second");
        Assert.That(ExecutionEnvironmentContext.Current, Is.Null);

        using (ExecutionEnvironmentContext.Push(first))
        {
            Assert.That(ExecutionEnvironmentContext.Current, Is.SameAs(first));
            using (ExecutionEnvironmentContext.Push(second))
                Assert.That(ExecutionEnvironmentContext.Current, Is.SameAs(second));
            Assert.That(ExecutionEnvironmentContext.Current, Is.SameAs(first));
        }
        Assert.That(ExecutionEnvironmentContext.Current, Is.Null);

        try
        {
            using (ExecutionEnvironmentContext.Push(first))
                throw new InvalidOperationException("boom");
        }
        catch (InvalidOperationException)
        {
        }
        Assert.That(ExecutionEnvironmentContext.Current, Is.Null);
    }

    [Test]
    public async Task Missing_snapshot_terminal_cleanup_releases_live_handle_and_closes_dead_acquisition()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = Options(provider);
        var coordinator = Coordinator(store, provider, options);
        string handle;
        string checkpointId;
        using (var first = Session(coordinator, "run-terminal-cleanup", 1))
        {
            handle = await first.GetHandleAsync();
            var inner = new RecordingSink();
            await first.DecorateCheckpointSink(inner).SaveAsync(Checkpoint(AgentTurnCheckpointBoundary.ApprovalSuspended));
            checkpointId = inner.Checkpoints.Single().EnvironmentCheckpointId!;
        }
        provider.MarkCheckpointMissing(checkpointId);

        using (var resumed = Session(coordinator, "run-terminal-cleanup", 2))
        {
            Assert.CatchAsync<EnvironmentCheckpointUnavailableException>(async () =>
                await resumed.PrepareResumeAsync(checkpointId));
            await resumed.ApplyTerminalPolicyAsync();
        }

        var binding = await store.GetAsync("run-terminal-cleanup");
        Assert.Multiple(() =>
        {
            Assert.That(provider.Calls.Any(call => call.Operation == "Release" && call.Handle == handle), Is.True);
            Assert.That(provider.LiveHandles, Is.Empty);
            Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
            Assert.That(binding.Handle, Is.Null);
        });
    }
}
