using Microsoft.Extensions.AI;
using MyAgents.Core.Execution;

namespace MyAgents.Runtime.Chat;

/// <summary>
/// Applies a <see cref="ToolOutputBudget"/> to a turn's transcript as it grows (RFC 0016).
/// </summary>
/// <remarks>
/// One instance per turn. It walks the transcript newest-first on each completed round, so a result's age is measured
/// in results rather than in rounds, and it rewrites only the text of a <see cref="FunctionResultContent"/>. The
/// message and its call identifier are left in place, which is what keeps every call paired with exactly one result.
/// Each result is reduced at most once per turn (and across durable checkpoint resumes).
/// </remarks>
internal sealed class ToolOutputBudgetApplier
{
    private readonly ToolOutputBudget? _budget;
    private readonly IToolOutputReducer? _reducer;
    private HashSet<string>? _reducedCallIds;
    private HashSet<(int MessageIndex, int ContentIndex)>? _reducedPositions;

    public ToolOutputBudgetApplier(
        ToolOutputBudget? budget,
        IReadOnlyList<string>? alreadyReducedCallIds = null)
    {
        _budget = budget;
        _reducer = budget?.ResolveReducer();
        if (alreadyReducedCallIds is { Count: > 0 })
            _reducedCallIds = new HashSet<string>(alreadyReducedCallIds, StringComparer.Ordinal);
    }

    /// <summary>Characters dropped from the transcript so far this turn.</summary>
    public int ElidedCharacters { get; private set; }

    /// <summary>Snapshot of reduced call identifiers for checkpoint persistence, or <see langword="null"/> if none.</summary>
    public IReadOnlyList<string>? ReducedCallIdsSnapshot =>
        _reducedCallIds is { Count: > 0 } ? [.. _reducedCallIds] : null;

    /// <summary>
    /// Reduces every unreduced tool result that is older than the keep window or longer than the character allowance.
    /// </summary>
    /// <returns>Characters dropped by this call.</returns>
    public async ValueTask<int> ApplyAsync(
        List<ChatMessage> history,
        int round,
        CancellationToken cancellationToken = default)
    {
        if (_budget is null || _reducer is null || history.Count == 0)
            return 0;

        Dictionary<string, string>? toolNames = null;
        var elidedThisRound = 0;
        var age = 0;

        for (var messageIndex = history.Count - 1; messageIndex >= 0; messageIndex--)
        {
            var message = history[messageIndex];
            if (message.Role != ChatRole.Tool)
                continue;

            for (var contentIndex = message.Contents.Count - 1; contentIndex >= 0; contentIndex--)
            {
                if (message.Contents[contentIndex] is not FunctionResultContent result)
                    continue;

                age++;
                var callId = result.CallId ?? string.Empty;
                if (IsAlreadyReduced(callId, messageIndex, contentIndex))
                    continue;

                var payload = ToText(result.Result);
                var tooLong = payload.Length > _budget.MaxResultCharacters;
                var beyondKeepWindow = (age - 1) >= _budget.KeepRecentResults;

                if (!tooLong && !beyondKeepWindow)
                    continue;

                toolNames ??= ResolveToolNames(history);
                var preview = payload.Length <= _budget.MaxResultCharacters
                    ? payload
                    : payload[.._budget.MaxResultCharacters];
                var replacement = await _reducer.ReduceAsync(
                    new ToolOutputReduction(
                        ToolName: toolNames.GetValueOrDefault(callId, string.Empty),
                        CallId: callId,
                        Preview: preview,
                        OriginalLength: payload.Length,
                        MaxCharacters: _budget.MaxResultCharacters,
                        Round: round),
                    cancellationToken).ConfigureAwait(false);

                var contents = message.Contents.ToArray();
                contents[contentIndex] = new FunctionResultContent(callId, replacement);
                history[messageIndex] = new ChatMessage(message.Role, contents);

                MarkReduced(callId, messageIndex, contentIndex);

                var dropped = payload.Length - preview.Length;
                elidedThisRound += dropped;
            }
        }

        ElidedCharacters += elidedThisRound;
        return elidedThisRound;
    }

    private bool IsAlreadyReduced(string callId, int messageIndex, int contentIndex) =>
        callId.Length > 0
            ? _reducedCallIds?.Contains(callId) == true
            : _reducedPositions?.Contains((messageIndex, contentIndex)) == true;

    private void MarkReduced(string callId, int messageIndex, int contentIndex)
    {
        if (callId.Length > 0)
        {
            _reducedCallIds ??= new HashSet<string>(StringComparer.Ordinal);
            _reducedCallIds.Add(callId);
        }
        else
        {
            _reducedPositions ??= [];
            _reducedPositions.Add((messageIndex, contentIndex));
        }
    }

    private static Dictionary<string, string> ResolveToolNames(List<ChatMessage> history)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in history)
        {
            foreach (var content in message.Contents)
            {
                if (content is FunctionCallContent call && !string.IsNullOrEmpty(call.CallId))
                    names[call.CallId] = call.Name ?? string.Empty;
            }
        }

        return names;
    }

    /// <summary>
    /// Projects a tool result to text. Binary parts have no lossless text projection, so they are described rather
    /// than embedded (RFC 0016: a documented limit, not a silent truncation).
    /// </summary>
    private static string ToText(object? result) => result switch
    {
        null => string.Empty,
        string text => text,
        IReadOnlyList<AIContent> parts => string.Join("\n", parts.Select(ToText)),
        AIContent content => ToText(content),
        _ => result.ToString() ?? string.Empty,
    };

    private static string ToText(AIContent content) => content switch
    {
        TextContent text => text.Text,
        DataContent data => $"<binary {data.MediaType ?? "application/octet-stream"} {data.Data.Length} bytes>",
        _ => content.ToString() ?? string.Empty,
    };
}
