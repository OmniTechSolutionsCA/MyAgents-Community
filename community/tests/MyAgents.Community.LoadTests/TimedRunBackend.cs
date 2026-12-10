using System.Diagnostics;
using MyAgents.Core.Execution;

namespace MyAgents.Community.LoadTests;

/// <summary>
/// Times the operations a worker performs, by sitting between the hosted worker and the real backend. Measuring the
/// shipped path (rather than a hand-driven loop) is the point: it is where claim, renewal and completion actually run.
/// </summary>
internal sealed class TimedRunBackend(IAgentRunBackend inner, LoadMetrics metrics) : IAgentRunBackend
{
    public async ValueTask<AgentRunSubmission> SubmitAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await inner.SubmitAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            metrics.RecordFailure();
            throw;
        }
        finally
        {
            metrics.RecordSubmit(Stopwatch.GetElapsedTime(started));
        }
    }

    public ValueTask<AgentRunRecord?> GetAsync(string runId, CancellationToken cancellationToken = default)
        => inner.GetAsync(runId, cancellationToken);

    public ValueTask<AgentRunLease?> ClaimAsync(
        string workerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
        => ClaimAsync(workerId, leaseDuration, filter: null, cancellationToken);

    public async ValueTask<AgentRunLease?> ClaimAsync(
        string workerId,
        TimeSpan leaseDuration,
        AgentRunClaimFilter? filter,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        AgentRunLease? lease;
        try
        {
            lease = await inner.ClaimAsync(workerId, leaseDuration, filter, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            metrics.RecordFailure();
            throw;
        }

        // Time-to-lease is the claim cost. A poll that finds nothing is idle overhead, measured separately so a busy
        // queue's numbers are not diluted by polling and an idle cluster's cost is still visible.
        var elapsed = Stopwatch.GetElapsedTime(started);
        if (lease is null)
            metrics.RecordIdlePoll(elapsed);
        else
            metrics.RecordClaim(elapsed);

        return lease;
    }

    public ValueTask<AgentRunLeaseRenewal> RenewLeaseAsync(
        AgentRunLease lease,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
        => inner.RenewLeaseAsync(lease, leaseDuration, cancellationToken);

    public ValueTask<bool> SaveCheckpointAsync(
        AgentRunLease lease,
        string checkpointJson,
        CancellationToken cancellationToken = default)
        => inner.SaveCheckpointAsync(lease, checkpointJson, cancellationToken);

    public async ValueTask<bool> CompleteAsync(
        AgentRunLease lease,
        string? outputJson = null,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await inner.CompleteAsync(lease, outputJson, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            metrics.RecordFailure();
            throw;
        }
        finally
        {
            metrics.RecordComplete(Stopwatch.GetElapsedTime(started));
        }
    }

    public ValueTask<bool> WaitForInputAsync(
        AgentRunLease lease,
        string checkpointJson,
        string pendingInputDescription,
        CancellationToken cancellationToken = default)
        => inner.WaitForInputAsync(lease, checkpointJson, pendingInputDescription, cancellationToken);

    public ValueTask<bool> ResumeAsync(
        string runId,
        string resumeInputJson,
        CancellationToken cancellationToken = default)
        => inner.ResumeAsync(runId, resumeInputJson, cancellationToken);

    public ValueTask<bool> RetryAsync(
        AgentRunLease lease,
        AgentRunFailure failure,
        TimeSpan retryDelay,
        CancellationToken cancellationToken = default)
        => inner.RetryAsync(lease, failure, retryDelay, cancellationToken);

    public ValueTask<bool> FailAsync(
        AgentRunLease lease,
        AgentRunFailure failure,
        CancellationToken cancellationToken = default)
        => inner.FailAsync(lease, failure, cancellationToken);

    public ValueTask<bool> CancelAsync(string runId, CancellationToken cancellationToken = default)
        => inner.CancelAsync(runId, cancellationToken);
}
