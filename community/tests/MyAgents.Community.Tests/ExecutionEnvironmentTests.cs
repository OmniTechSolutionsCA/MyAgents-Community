using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MyAgents.Core;
using MyAgents.Core.Environments;
using MyAgents.Core.Execution;
using MyAgents.Core.Workflows;
using MyAgents.Runtime.Workers;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class ExecutionEnvironmentTests
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private static JsonTypeInfo<T> TypeInfo<T>() => (JsonTypeInfo<T>)SerializerOptions.GetTypeInfo(typeof(T));

    private static ExecutionEnvironmentOptions NewOptions(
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

    private static ExecutionEnvironmentCoordinator NewCoordinator(
        IExecutionEnvironmentStore store,
        FakeExecutionEnvironmentProvider provider,
        ExecutionEnvironmentOptions? options = null,
        TimeProvider? clock = null)
        => new(
            store,
            new[] { provider },
            Microsoft.Extensions.Options.Options.Create(options ?? NewOptions(provider)),
            clock);

    private static ExecutionEnvironmentReaper NewReaper(
        IExecutionEnvironmentStore store,
        FakeExecutionEnvironmentProvider provider,
        IAgentRunBackend backend,
        ExecutionEnvironmentOptions? options = null,
        TimeProvider? clock = null)
        => new(
            store,
            new[] { provider },
            backend,
            Microsoft.Extensions.Options.Options.Create(options ?? NewOptions(provider)),
            NullLogger<ExecutionEnvironmentReaper>.Instance,
            clock);

    private static IEnvironmentRuntimeSession NewSession(
        ExecutionEnvironmentCoordinator coordinator,
        string runId,
        long fencingToken = 1,
        string? checkpointJson = null,
        string? resumeInputJson = null,
        string? scopeKey = "scope-1")
        => (IEnvironmentRuntimeSession)coordinator.CreateEnvironment(Lease(runId, fencingToken, checkpointJson, resumeInputJson, scopeKey));

    private static AgentRunLease Lease(
        string runId,
        long fencingToken = 1,
        string? checkpointJson = null,
        string? resumeInputJson = null,
        string? scopeKey = "scope-1",
        int attempt = 1,
        string inputJson = "{}")
        => new(
            runId,
            new AgentRunRequest("test", inputJson, ScopeKey: scopeKey),
            "worker-1",
            $"lease-{fencingToken}",
            fencingToken,
            attempt,
            0,
            DateTimeOffset.UtcNow.AddMinutes(5),
            checkpointJson,
            resumeInputJson);

    private static AgentTurnCheckpoint TurnCheckpoint(AgentTurnCheckpointBoundary boundary, int completedRounds = 1)
        => new(
            Version: 2,
            CompletedRounds: completedRounds,
            Transcript: [new AgentTurnCheckpointMessage("user", "hi")])
        {
            Boundary = boundary,
        };

    private static async Task<ExecutionEnvironmentBinding> WaitForBindingStatusAsync(
        IExecutionEnvironmentStore store,
        string bindingKey,
        EnvironmentBindingStatus status,
        TimeSpan timeout)
    {
        var giveUpAt = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < giveUpAt)
        {
            var binding = await store.GetAsync(bindingKey).ConfigureAwait(false);
            if (binding is not null && binding.Status == status)
                return binding;
            await Task.Delay(TimeSpan.FromMilliseconds(20)).ConfigureAwait(false);
        }

        Assert.Fail($"Binding '{bindingKey}' did not reach {status} within {timeout}.");
        throw new InvalidOperationException();
    }

    private static async Task<AgentRunRecord> WaitForRunStatusAsync(
        IAgentRunBackend backend,
        string runId,
        Func<AgentRunStatus, bool> predicate,
        TimeSpan timeout)
    {
        var giveUpAt = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < giveUpAt)
        {
            var record = await backend.GetAsync(runId).ConfigureAwait(false);
            if (record is not null && predicate(record.Status))
                return record;
            await Task.Delay(TimeSpan.FromMilliseconds(20)).ConfigureAwait(false);
        }

        Assert.Fail($"Run '{runId}' did not reach the expected status within {timeout}.");
        throw new InvalidOperationException();
    }

    // ------------------------------------------------------------------------------------------------------------
    // Core coordination
    // ------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Run_that_never_asks_for_an_environment_never_acquires_one()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var coordinator = NewCoordinator(store, provider);
        using var session = NewSession(coordinator, "run-never");

        await session.PrepareResumeAsync(null);
        await session.ApplyTerminalPolicyAsync();

        Assert.Multiple(() =>
        {
            Assert.That(provider.Calls, Is.Empty);
        });
        Assert.That(await store.GetAsync("run-never"), Is.Null);
    }

    [Test]
    public async Task Intent_flush_never_triggers_capture()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = NewOptions(provider, o => o.CapturePolicy = EnvironmentCapturePolicy.EveryRound);
        var coordinator = NewCoordinator(store, provider, options);
        using var session = NewSession(coordinator, "run-intent");
        await session.GetHandleAsync();
        var inner = new RecordingSink();
        var decorated = session.DecorateCheckpointSink(inner);

        await decorated.SaveAsync(TurnCheckpoint(AgentTurnCheckpointBoundary.ToolIntent));

        Assert.Multiple(() =>
        {
            Assert.That(provider.Calls.Any(c => c.Operation == "Capture"), Is.False);
            Assert.That(inner.Checkpoints, Has.Count.EqualTo(1));
            Assert.That(inner.Checkpoints[0].EnvironmentCheckpointId, Is.Null);
        });
    }

    [Test]
    public async Task Capture_failure_does_not_commit_the_agent_checkpoint()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var coordinator = NewCoordinator(store, provider);
        using var session = NewSession(coordinator, "run-capture-fail");
        await session.GetHandleAsync();
        provider.FailNext("Capture", new IOException("capture failed"));
        var inner = new RecordingSink();
        var decorated = session.DecorateCheckpointSink(inner);

        var exception = Assert.CatchAsync<IOException>(async () =>
            await decorated.SaveAsync(TurnCheckpoint(AgentTurnCheckpointBoundary.ApprovalSuspended)));

        var binding = await store.GetAsync("run-capture-fail");
        Assert.Multiple(() =>
        {
            Assert.That(inner.Checkpoints, Is.Empty, "the inner checkpoint must not be committed when capture fails");
            Assert.That(provider.Calls.Count(c => c.Operation == "Capture"), Is.EqualTo(1));
            Assert.That(binding!.Checkpoints, Is.Empty);
        });
    }

    [Test]
    public async Task Crash_after_commit_restores_the_committed_capture()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = NewOptions(provider, o => o.CapturePolicy = EnvironmentCapturePolicy.EveryRound);
        var coordinator = NewCoordinator(store, provider, options);
        string checkpointId;
        string handle;

        using (var first = NewSession(coordinator, "run-commit", fencingToken: 1))
        {
            handle = await first.GetHandleAsync();
            provider.SetState(handle, "round-1-state");
            var inner = new RecordingSink();
            await first.DecorateCheckpointSink(inner).SaveAsync(TurnCheckpoint(AgentTurnCheckpointBoundary.RoundCompleted));
            checkpointId = inner.Checkpoints.Single().EnvironmentCheckpointId!;
            provider.SetState(handle, "uncommitted-later-state");
        }

        using (var resumed = NewSession(coordinator, "run-commit", fencingToken: 2))
        {
            await resumed.PrepareResumeAsync(checkpointId);
            var restoredHandle = await resumed.GetHandleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(restoredHandle, Is.EqualTo(handle));
                Assert.That(provider.GetState(restoredHandle), Is.EqualTo("round-1-state"));
                Assert.That(provider.Calls.Last(c => c.Operation == "Restore").CheckpointId, Is.EqualTo(checkpointId));
            });
        }
    }

    [Test]
    public async Task EveryRound_crash_mid_round_restores_last_committed_capture()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = NewOptions(provider, o => o.CapturePolicy = EnvironmentCapturePolicy.EveryRound);
        var coordinator = NewCoordinator(store, provider, options);
        string checkpointId;

        using (var first = NewSession(coordinator, "run-mid-round", fencingToken: 1))
        {
            var handle = await first.GetHandleAsync();
            provider.SetState(handle, "committed");
            var inner = new RecordingSink();
            await first.DecorateCheckpointSink(inner).SaveAsync(TurnCheckpoint(AgentTurnCheckpointBoundary.RoundCompleted));
            checkpointId = inner.Checkpoints.Single().EnvironmentCheckpointId!;
        }

        using (var crashed = NewSession(coordinator, "run-mid-round", fencingToken: 2))
        {
            await crashed.PrepareResumeAsync(checkpointId);
            var handle = await crashed.GetHandleAsync();
            provider.SetState(handle, "uncommitted-mutation");
        }

        using (var retried = NewSession(coordinator, "run-mid-round", fencingToken: 3))
        {
            await retried.PrepareResumeAsync(checkpointId);
            var handle = await retried.GetHandleAsync();
            Assert.That(provider.GetState(handle), Is.EqualTo("committed"));
        }
    }

    [Test]
    public async Task OnSuspend_crash_mid_round_reattaches_live_environment()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = NewOptions(provider, o => o.CapturePolicy = EnvironmentCapturePolicy.OnSuspend);
        var coordinator = NewCoordinator(store, provider, options);
        string handle;

        using (var first = NewSession(coordinator, "run-reattach", fencingToken: 1))
        {
            handle = await first.GetHandleAsync();
            provider.SetState(handle, "started-call-effects");
        }

        using (var resumed = NewSession(coordinator, "run-reattach", fencingToken: 2))
        {
            await resumed.PrepareResumeAsync(null);
            var reattached = await resumed.GetHandleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(reattached, Is.EqualTo(handle));
                Assert.That(provider.GetState(reattached), Is.EqualTo("started-call-effects"));
                Assert.That(provider.Calls.Any(c => c.Operation == "Capture"), Is.False);
                Assert.That(provider.Calls.Count(c => c.Operation == "Acquire"), Is.EqualTo(1));
            });
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Missing_referenced_snapshot_fails_without_fresh_acquire(bool restoreInPlace)
    {
        var capabilities = EnvironmentCapabilities.Capture | EnvironmentCapabilities.LookupByKey |
            (restoreInPlace ? EnvironmentCapabilities.RestoreInPlace : EnvironmentCapabilities.None);
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider(capabilities: capabilities);
        var coordinator = NewCoordinator(store, provider);
        string checkpointId;

        using (var first = NewSession(coordinator, "run-missing", fencingToken: 1))
        {
            await first.GetHandleAsync();
            var inner = new RecordingSink();
            await first.DecorateCheckpointSink(inner).SaveAsync(TurnCheckpoint(AgentTurnCheckpointBoundary.ApprovalSuspended));
            checkpointId = inner.Checkpoints.Single().EnvironmentCheckpointId!;
        }

        provider.MarkCheckpointMissing(checkpointId);
        var freshAcquiresBefore = provider.Calls.Count(c => c.Operation == "Acquire" && c.CheckpointId is null);

        using var resumed = NewSession(coordinator, "run-missing", fencingToken: 2);
        var exception = Assert.CatchAsync<EnvironmentCheckpointUnavailableException>(async () =>
            await resumed.PrepareResumeAsync(checkpointId));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.ProviderId, Is.EqualTo(provider.ProviderId));
            Assert.That(exception.Message, Does.Not.Contain(checkpointId));
            Assert.That(provider.Calls.Count(c => c.Operation == "Acquire" && c.CheckpointId is null),
                Is.EqualTo(freshAcquiresBefore), "a missing capture must never be replaced by a fresh environment");
            Assert.That(
                provider.Calls.Count(c => c.Operation == "Acquire" && c.CheckpointId == checkpointId),
                Is.EqualTo(restoreInPlace ? 0 : 1));
        });
    }

    [Test]
    public async Task Transient_snapshot_restore_error_retries_same_reference()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var coordinator = NewCoordinator(store, provider);
        string checkpointId;

        using (var first = NewSession(coordinator, "run-transient", fencingToken: 1))
        {
            await first.GetHandleAsync();
            var inner = new RecordingSink();
            await first.DecorateCheckpointSink(inner).SaveAsync(TurnCheckpoint(AgentTurnCheckpointBoundary.ApprovalSuspended));
            checkpointId = inner.Checkpoints.Single().EnvironmentCheckpointId!;
        }

        provider.FailNext("Restore", new IOException("transient provider outage"));
        using (var failedAttempt = NewSession(coordinator, "run-transient", fencingToken: 2))
        {
            Assert.CatchAsync<IOException>(async () => await failedAttempt.PrepareResumeAsync(checkpointId));
        }

        using (var retried = NewSession(coordinator, "run-transient", fencingToken: 3))
        {
            await retried.PrepareResumeAsync(checkpointId);
            await retried.GetHandleAsync();
        }

        Assert.Multiple(() =>
        {
            Assert.That(provider.Calls.Where(c => c.Operation == "Restore").Select(c => c.CheckpointId),
                Is.EqualTo(new[] { checkpointId, checkpointId }));
            Assert.That(provider.Calls.Count(c => c.Operation == "Acquire"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Stale_worker_cannot_release_adopted_environment()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var coordinator = NewCoordinator(store, provider);
        string handle;

        using var stale = NewSession(coordinator, "run-fencing", fencingToken: 1);
        handle = await stale.GetHandleAsync();

        using var adopted = NewSession(coordinator, "run-fencing", fencingToken: 2);
        await adopted.PrepareResumeAsync(null);
        Assert.That(await adopted.GetHandleAsync(), Is.EqualTo(handle));

        await stale.ApplyTerminalPolicyAsync();

        var binding = await store.GetAsync("run-fencing");
        Assert.Multiple(() =>
        {
            Assert.That(provider.Calls.Any(c => c.Operation == "Release"), Is.False);
            Assert.That(provider.LiveHandles, Does.Contain(handle));
            Assert.That(binding!.Status, Is.Not.EqualTo(EnvironmentBindingStatus.Released));
        });
    }

    [Test]
    public async Task Acquire_crash_adopts_by_client_key_when_supported()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var coordinator = NewCoordinator(store, provider);
        const string runId = "run-adopt";
        const string clientKey = $"{runId}:env";
        var intent = new ExecutionEnvironmentBinding(
            runId,
            "scope-1",
            provider.ProviderId,
            clientKey,
            Handle: null,
            EnvironmentBindingStatus.Acquiring,
            Array.Empty<EnvironmentCheckpointRef>(),
            FencingToken: 1,
            Version: 0);
        Assert.That(await store.TrySaveAsync(intent), Is.True);
        var acquiredHandle = await provider.AcquireAsync(new EnvironmentSpec(provider.ProviderId, "test-template"), clientKey, null);

        using var resumed = NewSession(coordinator, runId, fencingToken: 2);
        await resumed.PrepareResumeAsync(null);
        var handle = await resumed.GetHandleAsync();
        var binding = await store.GetAsync(runId);

        Assert.Multiple(() =>
        {
            Assert.That(handle, Is.EqualTo(acquiredHandle));
            Assert.That(provider.LiveHandles, Is.EqualTo(new[] { acquiredHandle }));
            Assert.That(provider.Calls.Count(c => c.Operation == "Acquire"), Is.EqualTo(1));
            Assert.That(provider.Calls.Any(c => c.Operation == "Find"), Is.True);
            Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Active));
            Assert.That(binding.Handle, Is.EqualTo(acquiredHandle));
        });
    }

    [Test]
    public async Task Acquire_crash_without_lookup_leaves_documented_orphan()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider(capabilities: EnvironmentCapabilities.Capture);
        var options = NewOptions(provider);
        var backend = new InMemoryAgentRunBackend();
        var binding = new ExecutionEnvironmentBinding(
            "run-orphan",
            "scope-1",
            provider.ProviderId,
            "run-orphan:env",
            Handle: null,
            EnvironmentBindingStatus.Acquiring,
            Array.Empty<EnvironmentCheckpointRef>(),
            FencingToken: 1,
            Version: 0);
        await store.TrySaveAsync(binding);
        await provider.AcquireAsync(new EnvironmentSpec(provider.ProviderId, "test-template"), "run-orphan:env", null);

        await NewReaper(store, provider, backend, options).RunOnceAsync();

        var stored = await store.GetAsync("run-orphan");
        Assert.Multiple(() =>
        {
            Assert.That(stored!.Status, Is.EqualTo(EnvironmentBindingStatus.Acquiring));
            Assert.That(provider.Calls.Any(c => c.Operation == "Release"), Is.False);
            Assert.That(provider.LiveHandles, Has.Count.EqualTo(1), "the unnamed environment remains a provider-side orphan");
        });
    }

    [TestCase(EnvironmentSuspendPolicy.Suspend)]
    [TestCase(EnvironmentSuspendPolicy.CaptureAndRelease)]
    [TestCase(EnvironmentSuspendPolicy.KeepRunning)]
    public async Task Waiting_for_input_applies_suspend_policy(EnvironmentSuspendPolicy policy)
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = NewOptions(provider, o => o.SuspendPolicy = policy);
        var coordinator = NewCoordinator(store, provider, options);
        using var session = NewSession(coordinator, $"run-suspend-{policy}", fencingToken: 1);
        var handle = await session.GetHandleAsync();

        await session.ApplySuspendPolicyAsync();

        var binding = await store.GetAsync($"run-suspend-{policy}");
        var probe = await provider.ProbeAsync(handle);
        Assert.Multiple(() =>
        {
            switch (policy)
            {
                case EnvironmentSuspendPolicy.Suspend:
                    Assert.That(provider.Calls.Any(c => c.Operation == "Suspend"), Is.True);
                    Assert.That(provider.Calls.Any(c => c.Operation == "Release"), Is.False);
                    Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Suspended));
                    Assert.That(probe, Is.EqualTo(EnvironmentProbe.Suspended));
                    break;
                case EnvironmentSuspendPolicy.CaptureAndRelease:
                    Assert.That(provider.Calls.Any(c => c.Operation == "Release"), Is.True);
                    Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
                    Assert.That(binding.Handle, Is.Null);
                    Assert.That(provider.LiveHandles, Is.Empty);
                    break;
                case EnvironmentSuspendPolicy.KeepRunning:
                    Assert.That(provider.Calls.Any(c => c.Operation is "Suspend" or "Release"), Is.False);
                    Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Active));
                    Assert.That(provider.LiveHandles, Does.Contain(handle));
                    break;
            }
        });
    }

    [Test]
    public async Task Terminal_capture_then_release_captures_then_releases()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = NewOptions(provider, o => o.TerminalPolicy = EnvironmentTerminalPolicy.CaptureThenRelease);
        var coordinator = NewCoordinator(store, provider, options);
        using var session = NewSession(coordinator, "run-terminal-capture", fencingToken: 1);
        await session.GetHandleAsync();

        await session.ApplyTerminalPolicyAsync();

        var binding = await store.GetAsync("run-terminal-capture");
        Assert.Multiple(() =>
        {
            Assert.That(provider.Calls.Any(c => c.Operation == "Capture" && c.Label == "terminal"), Is.True);
            Assert.That(provider.Calls.Any(c => c.Operation == "Release"), Is.True);
            Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
            Assert.That(binding.Checkpoints, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Terminal_retain_keeps_environment_until_reaper_expiry()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = NewOptions(provider, o =>
        {
            o.TerminalPolicy = EnvironmentTerminalPolicy.Retain;
            o.RetainedDuration = TimeSpan.FromMinutes(10);
        });
        var backend = new InMemoryAgentRunBackend();
        var coordinator = NewCoordinator(store, provider, options, clock);
        var reaper = NewReaper(store, provider, backend, options, clock);
        using var session = NewSession(coordinator, "run-retain", fencingToken: 1);
        await session.GetHandleAsync();

        await session.ApplyTerminalPolicyAsync();
        var retained = await store.GetAsync("run-retain");
        await reaper.RunOnceAsync();

        Assert.Multiple(() =>
        {
            Assert.That(retained!.RetainedUntil, Is.EqualTo(clock.GetUtcNow().AddMinutes(10)));
            Assert.That(provider.Calls.Any(c => c.Operation == "Release"), Is.False);
        });

        clock.Advance(TimeSpan.FromMinutes(11));
        await reaper.RunOnceAsync();

        var released = await store.GetAsync("run-retain");
        Assert.Multiple(() =>
        {
            Assert.That(provider.Calls.Any(c => c.Operation == "Release"), Is.True);
            Assert.That(released!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
        });
    }

    [Test]
    public async Task Cancelled_unleased_run_is_released_by_reaper()
    {
        var backend = new InMemoryAgentRunBackend();
        var submission = await backend.SubmitAsync(new AgentRunRequest("test", "{}"));
        var lease = (await backend.ClaimAsync("worker-1", TimeSpan.FromMinutes(5)))!;
        Assert.That(lease.RunId, Is.EqualTo(submission.RunId));
        Assert.That(await backend.WaitForInputAsync(lease, "{}", "needs input"), Is.True);
        Assert.That(await backend.CancelAsync(submission.RunId), Is.True);

        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = NewOptions(provider);
        var coordinator = NewCoordinator(store, provider, options);
        using (var session = NewSession(coordinator, submission.RunId, fencingToken: lease.FencingToken))
            await session.GetHandleAsync();

        await NewReaper(store, provider, backend, options).RunOnceAsync();

        var binding = await store.GetAsync(submission.RunId);
        Assert.Multiple(() =>
        {
            Assert.That(provider.Calls.Any(c => c.Operation == "Release"), Is.True);
            Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
            Assert.That(provider.LiveHandles, Is.Empty);
        });
    }

    [Test]
    public async Task Crash_after_capture_before_commit_restores_previous_capture_and_reaper_deletes_unreferenced()
    {
        var backend = new InMemoryAgentRunBackend();
        var submission = await backend.SubmitAsync(new AgentRunRequest("test", "{}"));
        var lease = (await backend.ClaimAsync("worker-1", TimeSpan.FromMinutes(5)))!;
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = NewOptions(provider, o => o.CapturePolicy = EnvironmentCapturePolicy.EveryRound);
        var coordinator = NewCoordinator(store, provider, options);
        var reaper = NewReaper(store, provider, backend, options);
        using var session = NewSession(coordinator, submission.RunId, fencingToken: lease.FencingToken);
        var handle = await session.GetHandleAsync();

        provider.SetState(handle, "committed-state");
        var inner = new RecordingSink();
        await session.DecorateCheckpointSink(inner).SaveAsync(TurnCheckpoint(AgentTurnCheckpointBoundary.RoundCompleted));
        var committedCheckpointId = inner.Checkpoints.Single().EnvironmentCheckpointId!;

        provider.SetState(handle, "uncommitted-state");
        var uncommitted = await provider.CaptureAsync(handle, "uncommitted");
        var current = (await store.GetAsync(submission.RunId))!;
        Assert.That(await store.TrySaveAsync(current with { Checkpoints = current.Checkpoints.Append(uncommitted).ToArray() }), Is.True);

        Assert.That(await backend.SaveCheckpointAsync(
            lease,
            $"{{\"environmentCheckpointId\":\"{committedCheckpointId}\"}}"), Is.True);
        Assert.That(await backend.RetryAsync(
            lease,
            new AgentRunFailure("handler_failed", "simulated crash", Retryable: true),
            TimeSpan.FromMinutes(1)), Is.True);

        await reaper.RunOnceAsync();

        var cleaned = await store.GetAsync(submission.RunId);
        Assert.Multiple(() =>
        {
            Assert.That(cleaned!.Checkpoints.Select(c => c.Id), Is.EqualTo(new[] { committedCheckpointId }));
            Assert.That(provider.IsCheckpointAvailable(uncommitted.Id), Is.False,
                "the uncommitted capture must be deleted by the reaper");
        });

        using var resumed = NewSession(coordinator, submission.RunId, fencingToken: lease.FencingToken + 1);
        await resumed.PrepareResumeAsync(committedCheckpointId);
        var restoredHandle = await resumed.GetHandleAsync();
        Assert.That(provider.GetState(restoredHandle), Is.EqualTo("committed-state"));
    }

    // ------------------------------------------------------------------------------------------------------------
    // Built-in handler integration
    // ------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task ChatAgentRunHandler_persists_version_three_checkpoint_pair_when_environment_capture_commits()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = NewOptions(provider, o => o.CapturePolicy = EnvironmentCapturePolicy.OnSuspend);
        var coordinator = NewCoordinator(store, provider, options);
        var saved = new List<string>();
        var handler = new ChatAgentRunHandler(
            "chat-env",
            new StubSessionFactory(async (_, turnContext, cancellationToken) =>
            {
                Assert.That(turnContext.Capabilities.TryGet<ITurnCheckpointSink>(out var sink), Is.True);
                var environment = ExecutionEnvironmentContext.Current
                    ?? throw new InvalidOperationException("No ambient environment.");
                var handle = await environment.GetHandleAsync(cancellationToken);
                provider.SetState(handle, "workspace-state");
                await sink!.SaveAsync(TurnCheckpoint(AgentTurnCheckpointBoundary.ApprovalSuspended), cancellationToken);
                return new AgentTurnResult([], new AgentTurnTelemetry(TimeSpan.Zero));
            }),
            new AgentDefinition("env-agent", []),
            TypeInfo<IReadOnlyList<AgentMessage>>(),
            TypeInfo<ChatAgentRunCheckpoint>(),
            TypeInfo<ToolApprovalDecision>(),
            TypeInfo<AgentTurnResult>());
        var inputJson = JsonSerializer.Serialize<IReadOnlyList<AgentMessage>>(
            [AgentMessage.FromText("user", "run")], TypeInfo<IReadOnlyList<AgentMessage>>());
        var context = new AgentRunContext(Lease("chat-env-run", 1, scopeKey: null, inputJson: inputJson), (json, _) =>
        {
            saved.Add(json);
            return ValueTask.FromResult(true);
        });

        using (ExecutionEnvironmentContext.Push(NewSession(coordinator, "chat-env-run", fencingToken: 1, scopeKey: null)))
        {
            var result = await handler.ExecuteAsync(context);
            Assert.That(result.Disposition, Is.EqualTo(AgentRunHandlerDisposition.Completed));
        }

        var persisted = JsonSerializer.Deserialize<ChatAgentRunCheckpoint>(saved.Single(), TypeInfo<ChatAgentRunCheckpoint>());
        var binding = await store.GetAsync("chat-env-run");
        Assert.Multiple(() =>
        {
            Assert.That(persisted!.TurnCheckpoint, Is.Not.Null);
            Assert.That(persisted.TurnCheckpoint!.Version, Is.EqualTo(3));
            Assert.That(persisted.TurnCheckpoint.Boundary, Is.EqualTo(AgentTurnCheckpointBoundary.ApprovalSuspended));
            Assert.That(persisted.TurnCheckpoint.EnvironmentCheckpointId, Is.Not.Null);
            Assert.That(binding!.Checkpoints.Select(c => c.Id),
                Is.EqualTo(new[] { persisted.TurnCheckpoint.EnvironmentCheckpointId }));
        });
    }

    [Test]
    public async Task Pre_2_3_checkpoint_resumes_without_environment()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var coordinator = NewCoordinator(store, provider);
        TurnResumeState? capturedResumeState = null;
        var handler = new ChatAgentRunHandler(
            "chat-legacy-env",
            new StubSessionFactory((_, turnContext, _) =>
            {
                turnContext.Capabilities.TryGet<TurnResumeState>(out capturedResumeState);
                return ValueTask.FromResult(new AgentTurnResult([], new AgentTurnTelemetry(TimeSpan.Zero)));
            }),
            new AgentDefinition("legacy-agent", []),
            TypeInfo<IReadOnlyList<AgentMessage>>(),
            TypeInfo<ChatAgentRunCheckpoint>(),
            TypeInfo<ToolApprovalDecision>(),
            TypeInfo<AgentTurnResult>());
        var legacyCheckpoint = new ChatAgentRunCheckpoint(
            [AgentMessage.FromText("user", "old turn")],
            TurnCheckpoint: new AgentTurnCheckpoint(
                Version: 2,
                CompletedRounds: 1,
                Transcript: [new AgentTurnCheckpointMessage("user", "old turn")]));
        var checkpointJson = JsonSerializer.Serialize(legacyCheckpoint, TypeInfo<ChatAgentRunCheckpoint>());
        var context = new AgentRunContext(
            Lease("legacy-env-run", 1, checkpointJson: checkpointJson, scopeKey: null),
            (_, _) => ValueTask.FromResult(true));

        using (ExecutionEnvironmentContext.Push(NewSession(coordinator, "legacy-env-run", fencingToken: 1, scopeKey: null)))
        {
            var result = await handler.ExecuteAsync(context);
            Assert.That(result.Disposition, Is.EqualTo(AgentRunHandlerDisposition.Completed));
        }

        Assert.Multiple(() =>
        {
            Assert.That(capturedResumeState, Is.Not.Null);
            Assert.That(capturedResumeState!.Checkpoint.Boundary, Is.EqualTo(AgentTurnCheckpointBoundary.Unspecified));
            Assert.That(capturedResumeState.Checkpoint.EnvironmentCheckpointId, Is.Null);
            Assert.That(provider.Calls, Is.Empty);
        });
        Assert.That(await store.GetAsync("legacy-env-run"), Is.Null);
    }

    [Test]
    public async Task Workflow_snapshot_pairs_with_environment_capture()
    {
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var options = NewOptions(provider);
        var coordinator = NewCoordinator(store, provider, options);
        var workflow = new EnvironmmentSuspendingWorkflow(provider);
        var host = new WorkflowHost(new StubSessionFactory((_, _, _) =>
            ValueTask.FromResult(new AgentTurnResult([], new AgentTurnTelemetry(TimeSpan.Zero)))));
        var handler = new WorkflowAgentRunHandler<WorkflowState>(
            "wf-env",
            host,
            workflow,
            TypeInfo<WorkflowState>(),
            TypeInfo<WorkflowSnapshot>(),
            TypeInfo<ToolApprovalDecision>());
        var inputJson = JsonSerializer.Serialize(new WorkflowState(null), TypeInfo<WorkflowState>());
        var context = new AgentRunContext(
            Lease("wf-env-run", 1, scopeKey: null, inputJson: inputJson),
            (_, _) => ValueTask.FromResult(true));

        AgentRunHandlerResult result;
        using (ExecutionEnvironmentContext.Push(NewSession(coordinator, "wf-env-run", fencingToken: 1, scopeKey: null)))
            result = await handler.ExecuteAsync(context);

        var snapshot = JsonSerializer.Deserialize<WorkflowSnapshot>(result.CheckpointJson!, TypeInfo<WorkflowSnapshot>());
        var binding = await store.GetAsync("wf-env-run");
        Assert.Multiple(() =>
        {
            Assert.That(result.Disposition, Is.EqualTo(AgentRunHandlerDisposition.WaitingForInput));
            Assert.That(snapshot!.EnvironmentCheckpointId, Is.Not.Null);
            Assert.That(binding!.Checkpoints.Select(c => c.Id), Is.EqualTo(new[] { snapshot.EnvironmentCheckpointId }));
            Assert.That(provider.Calls.Any(c => c.Operation == "Capture" && c.Label == "workflow-suspend"), Is.True);
        });
    }

    // ------------------------------------------------------------------------------------------------------------
    // Hosted worker integration
    // ------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Worker_run_that_never_asks_for_an_environment_never_acquires_one()
    {
        var backend = new InMemoryAgentRunBackend();
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var submission = await backend.SubmitAsync(new AgentRunRequest("no-env", "{}"));
        var handler = new WorkerEnvironmentHandler("no-env", Provider: null);
        using var host = BuildWorkerHost(backend, handler, store, provider);

        await host.StartAsync();
        await WaitForRunStatusAsync(backend, submission.RunId, status => status == AgentRunStatus.Succeeded, TimeSpan.FromSeconds(10));
        await host.StopAsync();

        Assert.Multiple(() =>
        {
            Assert.That(provider.Calls, Is.Empty);
        });
        Assert.That(await store.GetAsync(submission.RunId), Is.Null);
    }

    [Test]
    public async Task Worker_suspends_and_releases_environment_across_waiting_and_resume()
    {
        var backend = new InMemoryAgentRunBackend();
        var store = new InMemoryExecutionEnvironmentStore();
        var provider = new FakeExecutionEnvironmentProvider();
        var submission = await backend.SubmitAsync(new AgentRunRequest("uses-env", "{}"));
        var handler = new WorkerEnvironmentHandler("uses-env", provider);
        using var host = BuildWorkerHost(backend, handler, store, provider);

        await host.StartAsync();
        await WaitForRunStatusAsync(backend, submission.RunId, status => status == AgentRunStatus.WaitingForInput, TimeSpan.FromSeconds(10));
        var releasedWhileWaiting = await WaitForBindingStatusAsync(
            store, submission.RunId, EnvironmentBindingStatus.Released, TimeSpan.FromSeconds(10));
        Assert.Multiple(() =>
        {
            Assert.That(releasedWhileWaiting.Handle, Is.Null);
            Assert.That(provider.LiveHandles, Is.Empty);
            Assert.That(provider.Calls.Any(c => c.Operation == "Release"), Is.True);
        });

        Assert.That(await backend.ResumeAsync(submission.RunId, "\"go\""), Is.True);
        await WaitForRunStatusAsync(backend, submission.RunId, status => status == AgentRunStatus.Succeeded, TimeSpan.FromSeconds(10));
        await host.StopAsync();

        var finalBinding = await store.GetAsync(submission.RunId);
        Assert.Multiple(() =>
        {
            Assert.That(handler.Attempts, Is.EqualTo(2));
            Assert.That(provider.Calls.Count(c => c.Operation == "Acquire"), Is.EqualTo(2));
            Assert.That(provider.LiveHandles, Is.Empty);
            Assert.That(finalBinding!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
        });
    }

    [Test]
    public async Task Worker_fails_run_with_stable_environment_loss_code_without_retry()
    {
        var backend = new InMemoryAgentRunBackend();
        var submission = await backend.SubmitAsync(new AgentRunRequest("fails-env", "{}"));
        var handler = new WorkerEnvironmentHandler("fails-env", Provider: null, throwCheckpointUnavailable: true);
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IAgentRunBackend>(backend);
        builder.Services.AddSingleton<IAgentRunHandler>(handler);
        builder.Services.AddMyAgentsRunWorker(options =>
        {
            options.MaxConcurrentRuns = 1;
            options.IdlePollInterval = TimeSpan.FromMilliseconds(20);
            options.LeaseDuration = TimeSpan.FromSeconds(30);
            options.LeaseRenewalInterval = TimeSpan.FromSeconds(10);
            options.BaseRetryDelay = TimeSpan.FromMilliseconds(20);
            options.MaximumRetryDelay = TimeSpan.FromMilliseconds(50);
        });
        using var host = builder.Build();

        await host.StartAsync();
        var record = await WaitForRunStatusAsync(
            backend, submission.RunId, status => status == AgentRunStatus.Failed, TimeSpan.FromSeconds(10));
        await host.StopAsync();

        Assert.Multiple(() =>
        {
            Assert.That(record.FailureCode, Is.EqualTo(EnvironmentFailureCodes.CheckpointUnavailable));
            Assert.That(record.Attempt, Is.EqualTo(1));
            Assert.That(handler.Attempts, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Local_provider_captures_suspends_restores_and_releases_workspace()
    {
        var root = Path.Combine(Path.GetTempPath(), $"myagents-local-env-{Guid.NewGuid():N}");
        try
        {
            var provider = new LocalExecutionEnvironmentProvider(root);
            var spec = new EnvironmentSpec(provider.ProviderId, "missing-template");
            var handle = await provider.AcquireAsync(spec, "run-local:env", from: null);
            await File.WriteAllTextAsync(Path.Combine(handle, "file.txt"), "v1");

            var checkpoint = await provider.CaptureAsync(handle, "round-1");
            await File.WriteAllTextAsync(Path.Combine(handle, "file.txt"), "v2");
            await provider.RestoreAsync(handle, checkpoint);

            Assert.That(await File.ReadAllTextAsync(Path.Combine(handle, "file.txt")), Is.EqualTo("v1"));

            await provider.SuspendAsync(handle);
            Assert.That(await provider.ProbeAsync(handle), Is.EqualTo(EnvironmentProbe.Suspended));
            await provider.ResumeAsync(handle);
            Assert.That(await provider.ProbeAsync(handle), Is.EqualTo(EnvironmentProbe.Running));

            await provider.ReleaseAsync(handle);
            Assert.That(await provider.ProbeAsync(handle), Is.EqualTo(EnvironmentProbe.Gone));

            Directory.Delete(Path.Combine(root, "checkpoints", checkpoint.Id), recursive: true);
            var exception = Assert.CatchAsync<EnvironmentCheckpointUnavailableException>(async () =>
                await provider.AcquireAsync(spec, "run-local-2:env", from: checkpoint));
            Assert.That(exception!.ProviderId, Is.EqualTo(provider.ProviderId));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static IHost BuildWorkerHost(
        IAgentRunBackend backend,
        IAgentRunHandler handler,
        IExecutionEnvironmentStore store,
        FakeExecutionEnvironmentProvider provider)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(backend);
        builder.Services.AddSingleton(handler);
        builder.Services.AddMyAgentsRunWorker(options =>
        {
            options.MaxConcurrentRuns = 1;
            options.IdlePollInterval = TimeSpan.FromMilliseconds(20);
            options.LeaseDuration = TimeSpan.FromSeconds(30);
            options.LeaseRenewalInterval = TimeSpan.FromSeconds(10);
            options.BaseRetryDelay = TimeSpan.FromMilliseconds(20);
            options.MaximumRetryDelay = TimeSpan.FromMilliseconds(50);
        }).AddExecutionEnvironments(env =>
        {
            env.UseStore(store);
            env.AddProvider(provider);
            env.UseSpec(provider.ProviderId, "test-template");
            env.UseCapturePolicy(EnvironmentCapturePolicy.OnSuspend);
            env.UseSuspendPolicy(EnvironmentSuspendPolicy.CaptureAndRelease);
            env.UseTerminalPolicy(EnvironmentTerminalPolicy.Release);
        });
        return builder.Build();
    }

    private sealed class RecordingSink : ITurnCheckpointSink
    {
        public List<AgentTurnCheckpoint> Checkpoints { get; } = [];

        public ValueTask SaveAsync(AgentTurnCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            Checkpoints.Add(checkpoint);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class WorkerEnvironmentHandler(
        string handlerId,
        FakeExecutionEnvironmentProvider? Provider,
        bool throwCheckpointUnavailable = false) : IAgentRunHandler
    {
        private int _attempts;

        public string HandlerId => handlerId;

        public int Attempts => Volatile.Read(ref _attempts);

        public async ValueTask<AgentRunHandlerResult> ExecuteAsync(
            AgentRunContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _attempts);
            if (throwCheckpointUnavailable)
                throw new EnvironmentCheckpointUnavailableException("fake");

            if (Provider is null)
                return AgentRunHandlerResult.Completed("{\"done\":true}");

            var environment = ExecutionEnvironmentContext.Current
                ?? throw new InvalidOperationException("No ambient environment was set for the run.");
            var handle = await environment.GetHandleAsync(cancellationToken);
            if (context.CheckpointJson is null)
            {
                Provider.SetState(handle, "waiting-state");
                return AgentRunHandlerResult.WaitingForInput("{\"waiting\":true}", "input required");
            }

            Provider.SetState(handle, "resumed-state");
            return AgentRunHandlerResult.Completed("{\"done\":true}");
        }
    }

    private sealed record WorkflowState(string? Reply);

    private sealed class EnvironmmentSuspendingWorkflow(FakeExecutionEnvironmentProvider provider) : IWorkflow<WorkflowState>
    {
        public string Id => "env-suspending";

        public int StateVersion => 1;

        public async ValueTask RunAsync(IWorkflowSession<WorkflowState> session, CancellationToken cancellationToken = default)
        {
            var environment = ExecutionEnvironmentContext.Current
                ?? throw new InvalidOperationException("No ambient environment was set for the workflow.");
            var handle = await environment.GetHandleAsync(cancellationToken);
            provider.SetState(handle, "workflow-state");
            throw new HumanInputRequiredException(
                session.CreateSnapshot() with { PendingHumanInput = new HumanInputRequest("ask", "Provide input") });
        }
    }

    private sealed class StubSessionFactory(
        Func<IReadOnlyList<AgentMessage>, AgentTurnContext, CancellationToken, ValueTask<AgentTurnResult>> onInvoke) : IAgentSessionFactory
    {
        public IAgentSession CreateSession(string sessionId, AgentDefinition definition)
            => new StubSession(sessionId, onInvoke);

        private sealed class StubSession(
            string sessionId,
            Func<IReadOnlyList<AgentMessage>, AgentTurnContext, CancellationToken, ValueTask<AgentTurnResult>> onInvoke) : IAgentSession
        {
            public string SessionId => sessionId;

            public IReadOnlyList<IAgentCapability> Capabilities => [];

            public ValueTask<AgentTurnResult> InvokeAsync(
                IReadOnlyList<AgentMessage> messages,
                CancellationToken cancellationToken = default)
                => InvokeAsync(messages, configureContext: null, cancellationToken);

            public ValueTask<AgentTurnResult> InvokeAsync(
                IReadOnlyList<AgentMessage> messages,
                Action<AgentTurnContext>? configureContext,
                CancellationToken cancellationToken = default)
            {
                var turnContext = new AgentTurnContext(
                    sessionId,
                    messages,
                    new AgentTurnServices(new ServiceCollection().BuildServiceProvider()));
                configureContext?.Invoke(turnContext);
                return onInvoke(messages, turnContext, cancellationToken);
            }

            public IAsyncEnumerable<AgentTurnResult> InvokeStreamingAsync(
                IReadOnlyList<AgentMessage> messages,
                CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public void Dispose() { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class TestClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
