using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0011 §6.4: the outcomes a worker records for a finished or cancelled attempt. Each test drives the real hosted
/// worker against an <see cref="InMemoryAgentRunBackend"/> so the observable result is the durable run record.
/// </summary>
[TestFixture]
public sealed class WorkerRunOutcomeTests
{
    /// <summary>W3: a handler that cancels itself is retryable, not a permanent failure.</summary>
    [Test]
    public async Task Handler_that_cancels_itself_is_retried()
    {
        var backend = new InMemoryAgentRunBackend();
        var submission = await backend.SubmitAsync(new AgentRunRequest("self-cancelling", "{}", MaxAttempts: 3));

        var handler = new DelegatingHandler("self-cancelling", attempt =>
            attempt == 1
                ? throw new OperationCanceledException("The HTTP request timed out.")
                : ValueTask.FromResult(AgentRunHandlerResult.Completed("{\"ok\":true}")));

        using var host = BuildHost(backend, handler);
        await host.StartAsync();
        var record = await WaitForTerminalAsync(backend, submission.RunId, TimeSpan.FromSeconds(10));
        await host.StopAsync();

        Assert.Multiple(() =>
        {
            Assert.That(record.Status, Is.EqualTo(AgentRunStatus.Succeeded),
                "A handler timeout must be retried, not recorded as a permanent failure.");
            Assert.That(record.Attempt, Is.EqualTo(2));
            Assert.That(record.FailureCount, Is.EqualTo(1));
            Assert.That(record.FailureCode, Is.EqualTo("handler_cancelled"));
            Assert.That(handler.Attempts, Is.EqualTo(2));
        });
    }

    /// <summary>W4: execution stopped by the run's deadline is a deadline failure, not a success.</summary>
    [Test]
    public async Task Run_cancelled_by_its_deadline_is_recorded_as_DeadlineExceeded()
    {
        var backend = new InMemoryAgentRunBackend();
        var submission = await backend.SubmitAsync(new AgentRunRequest(
            "deadline-ignoring",
            "{}",
            Deadline: DateTimeOffset.UtcNow.AddMilliseconds(150)));

        // The handler ignores the cancellation it is given and reports success after the deadline has passed.
        var handler = new DelegatingHandler("deadline-ignoring", async _ =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(700)).ConfigureAwait(false);
            return AgentRunHandlerResult.Completed("{\"late\":true}");
        });

        using var host = BuildHost(backend, handler);
        await host.StartAsync();
        var record = await WaitForTerminalAsync(backend, submission.RunId, TimeSpan.FromSeconds(10));
        await host.StopAsync();

        Assert.Multiple(() =>
        {
            Assert.That(record.Status, Is.EqualTo(AgentRunStatus.DeadlineExceeded),
                "A run stopped by its deadline must not be recorded as Succeeded.");
            Assert.That(record.OutputJson, Is.Null);
        });
    }

    /// <summary>W5/D3: a result that lands as the host stops is persisted rather than discarded.</summary>
    [Test]
    public async Task Result_finishing_during_shutdown_is_persisted()
    {
        var backend = new InMemoryAgentRunBackend();
        var submission = await backend.SubmitAsync(new AgentRunRequest("slow-finisher", "{}"));

        var handler = new SlowFinishingHandler("slow-finisher");
        using var host = BuildHost(backend, handler);
        await host.StartAsync();
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Begin shutdown while the handler is still running, then let it finish.
        var stopTask = host.StopAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
        handler.Release.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(10));

        var record = await backend.GetAsync(submission.RunId);
        Assert.Multiple(() =>
        {
            Assert.That(record!.Status, Is.EqualTo(AgentRunStatus.Succeeded),
                "A handler result must be written even when shutdown has begun.");
            Assert.That(record.OutputJson, Is.EqualTo("{\"finished\":true}"));
        });
    }

    private static IHost BuildHost(IAgentRunBackend backend, IAgentRunHandler handler)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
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
        });

        return builder.Build();
    }

    private static async Task<AgentRunRecord> WaitForTerminalAsync(
        IAgentRunBackend backend,
        string runId,
        TimeSpan timeout)
    {
        var giveUpAt = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < giveUpAt)
        {
            var record = await backend.GetAsync(runId).ConfigureAwait(false);
            if (record is not null &&
                record.Status is AgentRunStatus.Succeeded or AgentRunStatus.Failed
                    or AgentRunStatus.Cancelled or AgentRunStatus.DeadlineExceeded)
            {
                return record;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20)).ConfigureAwait(false);
        }

        Assert.Fail($"Run '{runId}' did not reach a terminal state within {timeout}.");
        throw new InvalidOperationException();
    }

    private sealed class DelegatingHandler(
        string handlerId,
        Func<int, ValueTask<AgentRunHandlerResult>> execute) : IAgentRunHandler
    {
        private int _attempts;

        public string HandlerId => handlerId;

        public int Attempts => Volatile.Read(ref _attempts);

        public ValueTask<AgentRunHandlerResult> ExecuteAsync(
            AgentRunContext context,
            CancellationToken cancellationToken = default)
            => execute(Interlocked.Increment(ref _attempts));
    }

    private sealed class SlowFinishingHandler(string handlerId) : IAgentRunHandler
    {
        public string HandlerId => handlerId;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<AgentRunHandlerResult> ExecuteAsync(
            AgentRunContext context,
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            return AgentRunHandlerResult.Completed("{\"finished\":true}");
        }
    }
}
