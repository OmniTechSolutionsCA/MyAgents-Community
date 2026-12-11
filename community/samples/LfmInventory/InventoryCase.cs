namespace LfmInventory;

internal sealed record InventoryCase(string Id, string Category, string Prompt,
    string ExpectedAnswer, InventoryCall[] ExpectedCalls)
{
    public static InventoryCase Warmup { get; } = Direct("warmup", "P104", "south", "19");

    public static IReadOnlyList<InventoryCase> Measured { get; } =
    [
        Direct("direct-1", "P104", "north", "37"),
        Direct("direct-2", "P205", "south", "28"),
        Direct("direct-3", "P309", "north", "0"),
        Direct("direct-4", "P408", "south", "12"),
        Dependent("dependent-1", "Desk Lamp", "P104", "north", "37"),
        Dependent("dependent-2", "Cable Tray", "P205", "north", "6"),
        Dependent("dependent-3", "Monitor Stand", "P309", "south", "45"),
        new("clarify-1", "clarification", "How many units of SKU P104 are in stock?", "warehouse", []),
        new("clarify-2", "clarification", "How many units are in stock at warehouse north?", "product", []),
        new("clarify-3", "clarification", "How many Desk Lamps are in stock?", "warehouse", []),
    ];

    private static InventoryCase Direct(string id, string sku, string warehouse, string quantity) =>
        new(id, "direct", $"How many units of SKU {sku} are at warehouse {warehouse}?",
            quantity, [StockCall(sku, warehouse)]);

    private static InventoryCase Dependent(string id, string product, string sku, string warehouse, string quantity) =>
        new(id, "dependent", $"How many units of {product} are at warehouse {warehouse}?",
            quantity, [new("find_sku", new Dictionary<string, string> { ["product_name"] = product }),
                StockCall(sku, warehouse)]);

    private static InventoryCall StockCall(string sku, string warehouse) =>
        new("get_stock", new Dictionary<string, string> { ["sku"] = sku, ["warehouse"] = warehouse });
}
