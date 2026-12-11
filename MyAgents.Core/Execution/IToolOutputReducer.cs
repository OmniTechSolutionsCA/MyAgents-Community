namespace MyAgents.Core.Execution;

/// <summary>
/// The inputs a <see cref="IToolOutputReducer"/> receives when a tool result is larger than the turn's allowance
/// or older than the turn's keep window (RFC 0016).
/// </summary>
/// <param name="ToolName">Name of the tool that produced the result, when the call is still resolvable in the transcript.</param>
/// <param name="CallId">Identifier of the tool call this result answers. Never changed by reduction.</param>
/// <param name="Preview">The head of the payload, at most <paramref name="MaxCharacters"/> characters.</param>
/// <param name="OriginalLength">Length of the full payload before reduction.</param>
/// <param name="MaxCharacters">Character allowance in force for this turn.</param>
/// <param name="Round">Zero-based tool round the result came from.</param>
/// <remarks>
/// Reduction must never remove the result or change <paramref name="CallId"/>: providers reject a tool call with no
/// result, so the runtime keeps one message per call and reduces only its text.
/// </remarks>
public readonly record struct ToolOutputReduction(
    string ToolName,
    string CallId,
    string Preview,
    int OriginalLength,
    int MaxCharacters,
    int Round);

/// <summary>
/// Renders the replacement text kept in the turn transcript for a tool result that exceeds the turn's allowance.
/// </summary>
/// <remarks>
/// Implementations must be deterministic for a given <see cref="ToolOutputReduction"/>: the same reduction must always
/// produce the same text, so a resumed turn and a fresh turn produce identical provider requests. Summarising reducers
/// that call a model belong behind this contract and are not enabled by default.
/// </remarks>
public interface IToolOutputReducer
{
    /// <summary>
    /// Returns the text that replaces the tool result in the transcript.
    /// </summary>
    /// <param name="reduction">The payload being reduced and the allowance in force.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// Replacement text. Implementations that throw fail the turn; the runtime does not fall back to unbounded output.
    /// </returns>
    ValueTask<string> ReduceAsync(ToolOutputReduction reduction, CancellationToken cancellationToken = default);
}
