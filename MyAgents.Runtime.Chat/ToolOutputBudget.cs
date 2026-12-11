using System.Text.Json;
using MyAgents.Core.Execution;

namespace MyAgents.Runtime.Chat;

/// <summary>
/// Bounds how much of a tool result a turn carries into subsequent provider requests and checkpoints (RFC 0016).
/// </summary>
/// <remarks>
/// <para>
/// Set this on <see cref="ChatClientRuntimeOptions"/> to opt in. Leaving it <see langword="null"/> preserves the
/// pre-3.0 behaviour, where a tool result of any size is passed through verbatim.
/// </para>
/// <para>
/// The budget is applied after each completed tool round, so it bounds both the next provider request and the
/// checkpoint written for that round. Tool messages are never removed and call identifiers are never rewritten, so
/// every result still answers exactly one call.
/// </para>
/// </remarks>
public sealed class ToolOutputBudget
{
    /// <summary>
    /// Number of most recent tool results kept verbatim regardless of the round they came from. Results older than
    /// this window are reduced even when they are small. Defaults to <c>2</c>.
    /// </summary>
    public int KeepRecentResults { get; set; } = 2;

    /// <summary>
    /// Characters kept per tool result. A result longer than this is reduced even inside the keep window, which is
    /// what bounds a single oversized payload. Must be at least <c>1</c>. Defaults to <c>4000</c>.
    /// </summary>
    public int MaxResultCharacters { get; set; } = 4_000;

    /// <summary>
    /// Reducer that renders the replacement text. <see langword="null"/> uses <see cref="PreviewToolOutputReducer"/>,
    /// which keeps the head of the payload plus a marker recording the original length.
    /// </summary>
    public IToolOutputReducer? Reducer { get; set; }

    internal IToolOutputReducer ResolveReducer() => Reducer ?? PreviewToolOutputReducer.Instance;

    internal void Validate()
    {
        if (MaxResultCharacters < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxResultCharacters), "MaxResultCharacters must be at least one.");
        if (KeepRecentResults < 0)
            throw new ArgumentOutOfRangeException(nameof(KeepRecentResults), "KeepRecentResults must not be negative.");
    }
}
