using MyAgents.Core;

namespace LfmInventory;

internal sealed class InventoryFeature(List<InventoryCall> calls) : IAgentFeature
{
    private static readonly Dictionary<string, string> Products = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Desk Lamp"] = "P104",
        ["Cable Tray"] = "P205",
        ["Monitor Stand"] = "P309",
        ["Keyboard Mat"] = "P408",
    };

    private static readonly Dictionary<(string Sku, string Warehouse), string> Stock = new()
    {
        [("P104", "north")] = "37",
        [("P104", "south")] = "19",
        [("P205", "north")] = "6",
        [("P205", "south")] = "28",
        [("P309", "north")] = "0",
        [("P309", "south")] = "45",
        [("P408", "south")] = "12",
    };

    private readonly InventoryTool _findSku = new("find_sku", "Returns the SKU for a product name.",
        """{"type":"object","properties":{"product_name":{"type":"string"}},"required":["product_name"],"additionalProperties":false}""",
        args => Products.GetValueOrDefault(args.GetValueOrDefault("product_name", ""), "Unknown product."),
        calls);

    private readonly InventoryTool _getStock = new("get_stock", "Returns the quantity for a SKU at a warehouse.",
        """{"type":"object","properties":{"sku":{"type":"string"},"warehouse":{"type":"string"}},"required":["sku","warehouse"],"additionalProperties":false}""",
        args => Stock.GetValueOrDefault((args.GetValueOrDefault("sku", ""), args.GetValueOrDefault("warehouse", "")),
            "Stock record not found."),
        calls);

    public double ToolMilliseconds => _findSku.ElapsedMilliseconds + _getStock.ElapsedMilliseconds;

    public void Contribute(AgentAssembly assembly)
    {
        assembly.Prompts.AddSystem(
            "Answer inventory questions. If the product or warehouse is missing, ask for that field before calling any tool. "
            + "If the user provides a product name instead of a SKU, call find_sku first. "
            + "Call get_stock with the SKU and warehouse. Return only the integer from the stock result.");
        assembly.Tools.Add(_findSku);
        assembly.Tools.Add(_getStock);
    }
}
