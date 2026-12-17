using MyAgents.Core.Environments;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

/// <summary>
/// The fake provider is what every RFC 0019 coordination test stands on, so its semantics are pinned here: it must
/// behave like a provider that honours the <see cref="IExecutionEnvironmentProvider"/> contract, refuse what it does not
/// declare, and fail on demand at any call.
/// </summary>
public sealed class FakeExecutionEnvironmentProviderTests
{
    private static readonly EnvironmentSpec Spec = new("fake", "base");

    [Test]
    public async Task Acquire_creates_a_running_environment_and_release_ends_it()
    {
        var provider = new FakeExecutionEnvironmentProvider();

        var handle = await provider.AcquireAsync(Spec, "run-1:env", from: null);

        Assert.That(await provider.ProbeAsync(handle), Is.EqualTo(EnvironmentProbe.Running));
        Assert.That(provider.LiveEnvironmentCount, Is.EqualTo(1));

        await provider.ReleaseAsync(handle);
        await provider.ReleaseAsync(handle); // releasing what is gone succeeds

        Assert.That(await provider.ProbeAsync(handle), Is.EqualTo(EnvironmentProbe.Gone));
        Assert.That(provider.LiveEnvironmentCount, Is.Zero);
    }

    [Test]
    public async Task Acquire_is_idempotent_on_the_client_key_with_lookup()
    {
        var provider = new FakeExecutionEnvironmentProvider();

        var first = await provider.AcquireAsync(Spec, "run-1:env", from: null);
        var second = await provider.AcquireAsync(Spec, "run-1:env", from: null);

        Assert.Multiple(async () =>
        {
            Assert.That(second, Is.EqualTo(first));
            Assert.That(await provider.FindAsync("run-1:env"), Is.EqualTo(first));
            Assert.That(await provider.FindAsync("run-2:env"), Is.Null);
            Assert.That(provider.LiveEnvironmentCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Acquire_without_lookup_creates_a_new_environment_each_time()
    {
        var provider = new FakeExecutionEnvironmentProvider(EnvironmentCapabilities.Capture);

        var first = await provider.AcquireAsync(Spec, "run-1:env", from: null);
        var second = await provider.AcquireAsync(Spec, "run-1:env", from: null);

        Assert.That(second, Is.Not.EqualTo(first));
        Assert.That(provider.LiveEnvironmentCount, Is.EqualTo(2));
        Assert.ThrowsAsync<NotSupportedException>(async () => await provider.FindAsync("run-1:env"));
    }

    [Test]
    public async Task Capture_and_restore_in_place_bring_back_the_captured_files()
    {
        var provider = new FakeExecutionEnvironmentProvider();
        var handle = await provider.AcquireAsync(Spec, "run-1:env", from: null);
        provider.WriteFile(handle, "a.txt", "one");

        var capture = await provider.CaptureAsync(handle, "round-1");
        provider.WriteFile(handle, "a.txt", "two");
        provider.WriteFile(handle, "b.txt", "uncommitted");

        await provider.RestoreAsync(handle, capture);

        Assert.That(provider.ReadFiles(handle), Is.EqualTo(new Dictionary<string, string> { ["a.txt"] = "one" }));
    }

    [Test]
    public async Task Acquire_from_a_capture_starts_with_its_files()
    {
        var provider = new FakeExecutionEnvironmentProvider();
        var original = await provider.AcquireAsync(Spec, "run-1:env", from: null);
        provider.WriteFile(original, "a.txt", "one");
        var capture = await provider.CaptureAsync(original, "suspend");
        await provider.ReleaseAsync(original);

        var restored = await provider.AcquireAsync(Spec, "run-1:env", from: capture);

        Assert.That(restored, Is.Not.EqualTo(original));
        Assert.That(provider.ReadFiles(restored)["a.txt"], Is.EqualTo("one"));
    }

    [Test]
    public async Task Acquire_from_a_capture_under_a_new_key_does_not_return_the_live_environment()
    {
        // RFC 0019 §5.5: a resume may acquire from a capture while the previous environment is still alive. The client
        // key is per lease, so an idempotent provider does not hand back the previous environment.
        var provider = new FakeExecutionEnvironmentProvider();
        var live = await provider.AcquireAsync(Spec, ExecutionEnvironmentBinding.ClientKeyFor("run-1", 1), from: null);
        provider.WriteFile(live, "a.txt", "captured");
        var capture = await provider.CaptureAsync(live, "suspend");
        provider.WriteFile(live, "a.txt", "ahead of the transcript");

        var restored = await provider.AcquireAsync(Spec, ExecutionEnvironmentBinding.ClientKeyFor("run-1", 2), from: capture);

        Assert.That(restored, Is.Not.EqualTo(live));
        Assert.That(provider.ReadFiles(restored)["a.txt"], Is.EqualTo("captured"));
    }

    [Test]
    public async Task A_lost_or_deleted_capture_is_reported_as_unavailable()
    {
        var provider = new FakeExecutionEnvironmentProvider();
        var handle = await provider.AcquireAsync(Spec, "run-1:env", from: null);
        var lost = await provider.CaptureAsync(handle, "one");
        var deleted = await provider.CaptureAsync(handle, "two");

        provider.LoseCheckpoint(lost.Id);
        await provider.DeleteCheckpointAsync(deleted);
        await provider.DeleteCheckpointAsync(deleted); // deleting what is gone succeeds

        Assert.Multiple(() =>
        {
            Assert.That(provider.HasCheckpoint(lost.Id), Is.False);
            var restore = Assert.ThrowsAsync<EnvironmentCheckpointUnavailableException>(
                async () => await provider.RestoreAsync(handle, lost));
            Assert.That(restore!.ProviderId, Is.EqualTo("fake"));
            Assert.That(restore.Message, Does.Not.Contain(lost.Id), "checkpoint IDs are not written into messages");
            Assert.ThrowsAsync<EnvironmentCheckpointUnavailableException>(
                async () => await provider.AcquireAsync(Spec, "run-2:env", from: deleted));
        });
    }

    [Test]
    public async Task Suspend_and_resume_keep_the_environment()
    {
        var provider = new FakeExecutionEnvironmentProvider();
        var handle = await provider.AcquireAsync(Spec, "run-1:env", from: null);
        provider.WriteFile(handle, "a.txt", "kept");

        await provider.SuspendAsync(handle);
        Assert.That(await provider.ProbeAsync(handle), Is.EqualTo(EnvironmentProbe.Suspended));

        await provider.ResumeAsync(handle);
        Assert.That(await provider.ProbeAsync(handle), Is.EqualTo(EnvironmentProbe.Running));
        Assert.That(provider.ReadFiles(handle)["a.txt"], Is.EqualTo("kept"));
    }

    [Test]
    public async Task Undeclared_capabilities_are_refused()
    {
        var provider = new FakeExecutionEnvironmentProvider(EnvironmentCapabilities.None);
        var handle = await provider.AcquireAsync(Spec, "run-1:env", from: null);
        var capture = new EnvironmentCheckpointRef("snap", "snapshot", DateTimeOffset.UnixEpoch);

        Assert.Multiple(() =>
        {
            Assert.ThrowsAsync<NotSupportedException>(async () => await provider.CaptureAsync(handle, "x"));
            Assert.ThrowsAsync<NotSupportedException>(async () => await provider.RestoreAsync(handle, capture));
            Assert.ThrowsAsync<NotSupportedException>(async () => await provider.SuspendAsync(handle));
            Assert.ThrowsAsync<NotSupportedException>(async () => await provider.ResumeAsync(handle));
            Assert.ThrowsAsync<NotSupportedException>(async () => await provider.FindAsync("run-1:env"));
        });
    }

    [Test]
    public async Task An_expired_environment_is_gone_and_cannot_be_captured()
    {
        var provider = new FakeExecutionEnvironmentProvider();
        var handle = await provider.AcquireAsync(Spec, "run-1:env", from: null);

        provider.Expire(handle);

        Assert.That(await provider.ProbeAsync(handle), Is.EqualTo(EnvironmentProbe.Gone));
        Assert.That(await provider.FindAsync("run-1:env"), Is.Null);
        Assert.ThrowsAsync<InvalidOperationException>(async () => await provider.CaptureAsync(handle, "x"));
    }

    [Test]
    public async Task An_injected_failure_fails_the_next_call_of_that_operation_only_and_has_no_effect()
    {
        var provider = new FakeExecutionEnvironmentProvider();
        var handle = await provider.AcquireAsync(Spec, "run-1:env", from: null);
        provider.FailNext(FakeEnvironmentOperation.Capture, new TimeoutException("provider timeout"));

        Assert.ThrowsAsync<TimeoutException>(async () => await provider.CaptureAsync(handle, "first"));
        var capture = await provider.CaptureAsync(handle, "second");

        Assert.Multiple(() =>
        {
            Assert.That(provider.CallCount(FakeEnvironmentOperation.Capture), Is.EqualTo(2), "a failed call is still recorded");
            Assert.That(provider.CheckpointCount, Is.EqualTo(1), "the failed capture created nothing");
            Assert.That(provider.HasCheckpoint(capture.Id), Is.True);
        });
    }

    [Test]
    public async Task Calls_are_recorded_in_order_with_their_arguments()
    {
        var provider = new FakeExecutionEnvironmentProvider();
        var handle = await provider.AcquireAsync(Spec, "run-1:env", from: null);
        var capture = await provider.CaptureAsync(handle, "round-1");
        await provider.ReleaseAsync(handle);

        Assert.That(provider.Calls, Is.EqualTo(new[]
        {
            new FakeEnvironmentCall(FakeEnvironmentOperation.Acquire, Handle: null, ClientKey: "run-1:env"),
            new FakeEnvironmentCall(FakeEnvironmentOperation.Capture, Handle: handle, Label: "round-1"),
            new FakeEnvironmentCall(FakeEnvironmentOperation.Release, Handle: handle),
        }));
        Assert.That(capture.Kind, Is.EqualTo("snapshot"));
    }
}
