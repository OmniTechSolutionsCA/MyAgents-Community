using Microsoft.Extensions.AI;

namespace MyAgents.Testing;

/// <summary>
/// Built-in evaluator factories for <see cref="AgentEvalCase.CustomEvaluator"/>.
/// </summary>
public static class AgentEvalJudges
{
    /// <summary>
    /// Creates an LLM-as-a-Judge evaluator using any <see cref="IChatClient"/> and a grading <paramref name="rubric"/>.
    /// Returns <see langword="true"/> when the judge responds starting with <c>PASS</c> (case-insensitive).
    /// </summary>
    public static Func<AgentEvalOutcome, ValueTask<bool>> CreateLlmJudge(
        IChatClient judgeClient,
        string rubric)
    {
        ArgumentNullException.ThrowIfNull(judgeClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(rubric);

        return async outcome =>
        {
            var prompt = $"""
                You are a strict evaluation judge. Grade the assistant output against the rubric below.
                Reply with PASS or FAIL on the first line, followed by a brief reason.

                Rubric:
                {rubric}

                Assistant Output:
                {outcome.OutputText}
                """;

            var response = await judgeClient.GetResponseAsync(
                [new ChatMessage(ChatRole.User, prompt)]).ConfigureAwait(false);

            var verdict = response.Text?.TrimStart() ?? string.Empty;
            return verdict.StartsWith("PASS", StringComparison.OrdinalIgnoreCase);
        };
    }
}
