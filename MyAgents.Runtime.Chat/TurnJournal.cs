using MyAgents.Core;
using MyAgents.Core.Execution;

namespace MyAgents.Runtime.Chat;

/// <summary>
/// The turn's record of which tool calls have started or completed, carried in the checkpoint (RFC 0013). A resumed turn
/// consults it before invoking anything, so a call that already completed is never executed twice.
/// </summary>
internal sealed class TurnJournal
{
    private readonly Dictionary<string, int> _indexByCallId = new(StringComparer.Ordinal);
    private readonly List<AgentTurnJournalEntry> _entries = [];

    public TurnJournal(IReadOnlyList<AgentTurnJournalEntry>? seed = null)
    {
        if (seed is null)
            return;

        foreach (var entry in seed)
        {
            _indexByCallId[entry.CallId] = _entries.Count;
            _entries.Add(entry);
        }
    }

    public bool IsEmpty => _entries.Count == 0;

    /// <summary>True when an entry exists with a new state or payload that has not been checkpointed yet.</summary>
    public bool HasUncheckpointedChanges { get; private set; }

    /// <summary>
    /// A copy of the entries in the order they were first recorded. It is a copy so that a checkpoint already handed
    /// to a sink keeps the state it was saved with when the turn goes on to change the journal.
    /// </summary>
    public IReadOnlyList<AgentTurnJournalEntry> Snapshot => _entries.ToArray();

    public bool TryGetCompleted(string callId, out AgentTurnJournalEntry entry)
    {
        if (_indexByCallId.TryGetValue(callId, out var index) && _entries[index].State == AgentTurnJournalState.Completed)
        {
            entry = _entries[index];
            return true;
        }

        entry = null!;
        return false;
    }

    /// <summary>
    /// The operation ID this call must use: the one recorded when it first started, or <paramref name="proposed"/> for a
    /// call that has never run. Reusing the recorded value is what lets an external system deduplicate a retry.
    /// </summary>
    public string OperationIdFor(string callId, string proposed)
        => _indexByCallId.TryGetValue(callId, out var index) &&
           TurnCheckpointValidator.IsValidOperationId(_entries[index].OperationId)
            ? _entries[index].OperationId
            : proposed;

    public void Start(string callId, string name, string argumentsJson, string operationId)
    {
        if (_indexByCallId.TryGetValue(callId, out var index))
        {
            // A replayed call keeps its original valid operation ID and its unknown result until it completes again.
            var authoritativeOperationId = TurnCheckpointValidator.IsValidOperationId(_entries[index].OperationId)
                ? _entries[index].OperationId
                : operationId;
            _entries[index] = _entries[index] with
            {
                State = AgentTurnJournalState.Started,
                OperationId = authoritativeOperationId,
            };
            HasUncheckpointedChanges = true;
            return;
        }

        _indexByCallId[callId] = _entries.Count;
        _entries.Add(new AgentTurnJournalEntry(
            callId, name, argumentsJson, operationId, AgentTurnJournalState.Started));
        HasUncheckpointedChanges = true;
    }

    public void Complete(string callId, string? resultText, IReadOnlyList<AgentContent>? contentParts)
    {
        if (!_indexByCallId.TryGetValue(callId, out var index))
            return;

        _entries[index] = _entries[index] with
        {
            State = AgentTurnJournalState.Completed,
            ResultText = resultText,
            ContentParts = contentParts,
        };
        HasUncheckpointedChanges = true;
    }

    public void MarkCheckpointed() => HasUncheckpointedChanges = false;
}
