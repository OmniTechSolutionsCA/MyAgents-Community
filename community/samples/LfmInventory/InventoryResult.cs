namespace LfmInventory;

internal sealed record InventoryResult(bool Passed, double TurnMilliseconds, double ModelMilliseconds,
    int ModelRequests, int ToolCalls);
