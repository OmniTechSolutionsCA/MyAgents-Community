namespace MyAgents.Core.Execution;

/// <summary>
/// Shared, provider-neutral replay semantics for <see cref="IAgentRunControlPlane"/> implementations.
/// </summary>
/// <remarks>
/// A replay resubmits the source run's request (same handler, payload, scope, attempts, batch, and case) with the
/// idempotency key <c>replay:{sourceRunId}</c>. A source deadline is not copied verbatim: the original execution window
/// (<see cref="AgentRunRecord.Request"/> deadline minus <see cref="AgentRunRecord.CreatedAt"/>) is measured from the
/// replay instant, so a run that expired is not replayed into an already-expired deadline. Backends check idempotency
/// before admission, so replaying a run again returns the existing replay, even when the scope is at its
/// outstanding-run limit.
/// </remarks>
public static class AgentRunReplay
{
    /// <summary>Maximum rows one <see cref="ReplayBatchAsync"/> call examines before returning a resumable page.</summary>
    internal const int MaxRowsScannedPerCall = 5 * AgentRunQuery.MaxLimit;

    /// <summary>Returns <see langword="true"/> for terminal statuses that can be replayed.</summary>
    public static bool IsReplayable(AgentRunStatus status) =>
        status is AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.DeadlineExceeded;

    /// <summary>Returns the deterministic idempotency key used to replay <paramref name="sourceRunId"/>.</summary>
    public static string CreateIdempotencyKey(string sourceRunId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRunId);
        return "replay:" + sourceRunId;
    }

    /// <summary>Creates the idempotent replay request for <paramref name="source"/> at <paramref name="replayAt"/>.</summary>
    /// <param name="source">The terminal run being replayed.</param>
    /// <param name="replayAt">The instant the replay is submitted; anchors the preserved deadline window.</param>
    /// <exception cref="ArgumentException">
    /// The source deadline is at or before <see cref="AgentRunRecord.CreatedAt"/>, so the original execution window is not positive.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The preserved execution window cannot be represented at <paramref name="replayAt"/>.
    /// </exception>
    public static AgentRunRequest CreateRequest(AgentRunRecord source, DateTimeOffset replayAt)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (source.Request.Deadline is not { } original)
            return source.Request with { IdempotencyKey = CreateIdempotencyKey(source.RunId), Deadline = null };

        // B3: keep the original execution window instead of copying a deadline that has already elapsed.
        var window = original - source.CreatedAt;
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentException(
                $"Source run '{source.RunId}' has a nonpositive execution window: deadline '{original:O}' must be later than creation '{source.CreatedAt:O}'.",
                nameof(source));
        }

        DateTimeOffset deadline;
        try
        {
            deadline = replayAt + window;
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentOutOfRangeException(
                nameof(replayAt),
                replayAt,
                $"The preserved execution window for source run '{source.RunId}' cannot be represented at replay instant '{replayAt:O}'. {ex.Message}");
        }

        return source.Request with { IdempotencyKey = CreateIdempotencyKey(source.RunId), Deadline = deadline };
    }

    /// <summary>
    /// Shared implementation of <see cref="IAgentRunControlPlane.ReplayBatchAsync"/>: walks <paramref name="listing"/> with
    /// the keyset cursor, newest first, and submits each replayable run to <paramref name="submitter"/> straight from the
    /// listed record (no per-run reads).
    /// </summary>
    /// <remarks>
    /// <para>Non-replayable runs are skipped before <see cref="AgentRunQuery.Limit"/> applies. A non-replayable
    /// <see cref="AgentRunQuery.Status"/> filter returns an empty result without querying.</para>
    /// <para>One call examines at most 5 × <see cref="AgentRunQuery.MaxLimit"/> rows; when it stops early,
    /// <see cref="AgentRunReplayBatchResult.NextPage"/> resumes after the last examined run.</para>
    /// <para>Replays created by this call are newer than the cursor (given a non-decreasing clock), so the scan does not
    /// revisit them; they are also <see cref="AgentRunStatus.Queued"/>, which is not replayable.</para>
    /// <para>An <see cref="AgentRunAdmissionRejectedException"/> stops the batch and is returned in
    /// <see cref="AgentRunReplayBatchResult.AdmissionRejection"/>. An invalid source deadline window throws
    /// <see cref="ArgumentException"/> before that source is submitted. Other exceptions propagate, and because replay
    /// is idempotent the whole call can simply be retried.</para>
    /// </remarks>
    public static async ValueTask<AgentRunReplayBatchResult> ReplayBatchAsync(
        IAgentRunControlPlane listing,
        IAgentRunBackend submitter,
        AgentRunQuery filter,
        Func<DateTimeOffset>? replayClock = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(listing);
        ArgumentNullException.ThrowIfNull(submitter);
        ArgumentNullException.ThrowIfNull(filter);
        filter.Validate();

        if (filter.Status is { } status && !IsReplayable(status))
            return new AgentRunReplayBatchResult([], NextPage: null);

        var replayed = new List<AgentRunReplayedRun>(Math.Min(filter.Limit, 64));
        var cursor = filter;
        var scanned = 0;

        while (true)
        {
            var remaining = filter.Limit - replayed.Count;

            // With a replayable Status filter every row is a candidate; otherwise over-fetch to skip the rest cheaply.
            var pageSize = filter.Status is null ? remaining * 2 : remaining;
            pageSize = Math.Clamp(pageSize, 1, Math.Min(AgentRunQuery.MaxLimit, MaxRowsScannedPerCall - scanned));
            var page = await listing.ListRunsAsync(cursor with { Limit = pageSize }, cancellationToken).ConfigureAwait(false);

            foreach (var record in page)
            {
                if (IsReplayable(record.Status))
                {
                    AgentRunSubmission submission;
                    try
                    {
                        submission = await submitter.SubmitAsync(
                            CreateRequest(record, (replayClock ?? (static () => DateTimeOffset.UtcNow))()),
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (AgentRunAdmissionRejectedException ex)
                    {
                        // `cursor` still points just before this record, so the rejected run is retried on resume.
                        return new AgentRunReplayBatchResult(replayed, cursor, ex.Message);
                    }

                    replayed.Add(new AgentRunReplayedRun(record.RunId, submission));
                }

                scanned++;
                cursor = After(filter, record);
                if (replayed.Count == filter.Limit)
                    return new AgentRunReplayBatchResult(replayed, cursor);
            }

            if (page.Count < pageSize)
                return new AgentRunReplayBatchResult(replayed, NextPage: null);
            if (scanned >= MaxRowsScannedPerCall)
                return new AgentRunReplayBatchResult(replayed, cursor);
        }
    }

    private static AgentRunQuery After(AgentRunQuery filter, AgentRunRecord record) =>
        filter with { CreatedBefore = record.CreatedAt, CreatedBeforeRunId = record.RunId };
}
