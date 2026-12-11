using System.Text.Json;
using MyAgents.Core.Tools;

namespace LfmInventory;

internal sealed class StockTool(string warehouse) : ITool
{
    public const string ToolName = "get_stock";
    public string Name => ToolName;
    public string Description => "Returns the quantity for a SKU at a warehouse.";
    public string ParametersSchemaJson =>
        """
        {"type":"object","properties":{"sku":{"type":"string"},"warehouse":{"type":"string"}},"required":["sku","warehouse"],"additionalProperties":false}
        """;

    public bool Matched { get; private set; }
    public string Quantity => warehouse == "south" ? "19" : "37";

    public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var arguments = JsonDocument.Parse(jsonArguments);
        var root = arguments.RootElement;
        Matched = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("sku", out var sku) && sku.ValueKind == JsonValueKind.String
            && sku.ValueEquals("P104")
            && root.TryGetProperty("warehouse", out var location) && location.ValueKind == JsonValueKind.String
            && location.ValueEquals(warehouse);
        return ValueTask.FromResult(Matched ? Quantity : "Stock record not found.");
    }
}
