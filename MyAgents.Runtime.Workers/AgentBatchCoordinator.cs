using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MyAgents.Core.Execution;

namespace MyAgents.Runtime.Workers;

/// <summary>
/// Coordinates multi-agent fan-out and fan-in over any <see cref="IAgentRunBackend"/>
/// using <see cref="AgentRunRequest.BatchId"/>.
/// </summary>
public static class AgentBatchCoordinator
{
    /// <summary>
    /// Submits <paramref name="requests"/> as child runs under <paramref name="batchId"/>
    /// and returns the submitted child run identifiers.
    /// </summary>
    public static async ValueTask<IReadOnlyList<string>> FanOutAsync(
        IAgentRunBackend backend,
        string batchId,
        IReadOnlyList<AgentRunRequest> requests,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);
        ArgumentNullException.ThrowIfNull(requests);

        var runIds = new List<string>(requests.Count);
        foreach (var request in requests)
        {
            var batched = request with { BatchId = batchId };
            var submission = await backend.SubmitAsync(batched, cancellationToken).ConfigureAwait(false);
            runIds.Add(submission.RunId);
        }

        return runIds;
    }

    /// <summary>
    /// Checks whether all <paramref name="childRunIds"/> have reached a terminal state;
    /// if so, resumes <paramref name="parentRunId"/> with the serialized child <see cref="AgentRunRecord"/> list.
    /// </summary>
    public static async ValueTask<bool> TryFanInAsync(
        IAgentRunBackend backend,
        string parentRunId,
        IReadOnlyList<string> childRunIds,
        JsonTypeInfo<IReadOnlyList<AgentRunRecord>> recordsTypeInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentException.ThrowIfNullOrWhiteSpace(parentRunId);
        ArgumentNullException.ThrowIfNull(childRunIds);
        ArgumentNullException.ThrowIfNull(recordsTypeInfo);

        if (childRunIds.Count == 0)
            return false;

        var children = new List<AgentRunRecord>(childRunIds.Count);
        foreach (var childRunId in childRunIds)
        {
            var child = await backend.GetAsync(childRunId, cancellationToken).ConfigureAwait(false);
            if (child is null || !IsTerminal(child.Status))
                return false;

            children.Add(child);
        }

        var payloadJson = JsonSerializer.Serialize<IReadOnlyList<AgentRunRecord>>(children, recordsTypeInfo);
        return await backend.ResumeAsync(parentRunId, payloadJson, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsTerminal(AgentRunStatus status) =>
        status is AgentRunStatus.Succeeded
            or AgentRunStatus.Failed
            or AgentRunStatus.Cancelled
            or AgentRunStatus.DeadlineExceeded;
}
