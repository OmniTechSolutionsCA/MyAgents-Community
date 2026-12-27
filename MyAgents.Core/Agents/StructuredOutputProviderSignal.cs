namespace MyAgents.Core;

/// <summary>
/// Internal provider response metadata captured by the chat runtime so structured-output
/// middleware can distinguish provider enforcement failures from local JSON mismatches.
/// </summary>
internal sealed record StructuredOutputProviderSignal(
    string? FinishReason = null,
    string? StopReason = null,
    string? ErrorCode = null,
    string? ErrorMessage = null)
{
    public static StructuredOutputProviderSignal Empty { get; } = new();
}
