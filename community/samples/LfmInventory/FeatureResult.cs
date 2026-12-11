namespace LfmInventory;

internal sealed record FeatureResult(string Id, bool RuntimePassed, bool ModelPassed, string Answer,
    object? Evidence, double TurnMilliseconds = 0, string? Error = null, string Category = "feature")
{
    public bool Passed => RuntimePassed && ModelPassed && Error is null;
}
