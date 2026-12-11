namespace LfmInventory;

internal sealed record InventoryResult(string Id, string Category, string AnswerSource, bool TracePassed, bool AnswerPassed,
    double TurnMilliseconds, double ModelMilliseconds, double ToolMilliseconds, int ModelRequests,
    int ToolCalls, int? PromptTokens, int? CompletionTokens, string Prompt, string ExpectedAnswer,
    string Answer, InventoryCall[] ExpectedCalls,
    InventoryCall[] Calls, string? Error)
{
    public bool Passed => TracePassed && AnswerPassed && Error is null;
}
