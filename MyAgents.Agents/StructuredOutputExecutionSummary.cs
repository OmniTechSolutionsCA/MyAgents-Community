namespace MyAgents.Agents;

internal sealed record StructuredOutputExecutionSummary(
    int Attempts,
    IReadOnlyList<StructuredOutputFailureKind> Failures,
    int? PromptTokens,
    int? CompletionTokens);
