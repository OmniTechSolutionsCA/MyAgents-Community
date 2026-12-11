namespace LfmInventory;

internal sealed record InventoryCall(string Name, IReadOnlyDictionary<string, string> Arguments)
{
    public bool Matches(InventoryCall other) =>
        Name == other.Name && Arguments.Count == other.Arguments.Count
        && Arguments.All(argument => other.Arguments.TryGetValue(argument.Key, out var value)
            && value == argument.Value);
}
