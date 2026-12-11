using System.Text.Json;
using MyAgents.Core.Execution;

namespace MyAgents.Runtime.Chat;

/// <summary>
/// Default reducer for <see cref="ToolOutputBudget"/>: keeps the head of the payload and appends a marker recording
/// what was dropped.
/// </summary>
/// <remarks>
/// The output is JSON so a model can tell a reduced result from a real one, and so a caller can detect reduction
/// without knowing the budget that produced it. The preview is truncated before it is serialised, so escaping cannot
/// push the result past the allowance by more than the marker's own length.
/// </remarks>
internal sealed class PreviewToolOutputReducer : IToolOutputReducer
{
    private static readonly JsonSerializerOptions MarkerOptions = new(JsonSerializerDefaults.Web);

    public static PreviewToolOutputReducer Instance { get; } = new();

    public ValueTask<string> ReduceAsync(ToolOutputReduction reduction, CancellationToken cancellationToken = default)
    {
        var marker = new ToolOutputReductionMarker(
            Elided: true,
            Tool: reduction.ToolName,
            CallId: reduction.CallId,
            OriginalChars: reduction.OriginalLength,
            KeptChars: reduction.Preview.Length,
            MaxCharacters: reduction.MaxCharacters,
            Round: reduction.Round,
            Preview: reduction.Preview);
        return ValueTask.FromResult(JsonSerializer.Serialize(marker, MarkerOptions));
    }

    private sealed record ToolOutputReductionMarker(
        bool Elided,
        string Tool,
        string CallId,
        int OriginalChars,
        int KeptChars,
        int MaxCharacters,
        int Round,
        string Preview);
}
