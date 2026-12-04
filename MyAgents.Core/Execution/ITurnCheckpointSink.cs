namespace MyAgents.Core.Execution;

/// <summary>
/// Optional per-turn sink registered in <see cref="AgentTurnContext.Capabilities"/> that receives
/// <see cref="AgentTurnCheckpoint"/> snapshots after each completed tool round and when a turn
/// suspends for human-in-the-loop tool approval.
/// </summary>
public interface ITurnCheckpointSink
{
    /// <summary>
    /// Persists the supplied turn checkpoint. Implementations backed by a durable lease should
    /// throw if the lease has been lost so execution stops promptly.
    /// </summary>
    ValueTask SaveAsync(
        AgentTurnCheckpoint checkpoint,
        CancellationToken cancellationToken = default);
}
