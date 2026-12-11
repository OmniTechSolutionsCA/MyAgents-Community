using System.Diagnostics;
using System.Text.Json;
using MyAgents.Core.Tools;

namespace LfmInventory;

internal sealed class InventoryTool(
    string name,
    string description,
    string schema,
    Func<IReadOnlyDictionary<string, string>, string> lookup,
    List<InventoryCall> calls) : ITool
{
    public string Name => name;
    public string Description => description;
    public string ParametersSchemaJson => schema;
    public double ElapsedMilliseconds { get; private set; }

    public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var started = Stopwatch.GetTimestamp();
        using var arguments = JsonDocument.Parse(jsonArguments);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (arguments.RootElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in arguments.RootElement.EnumerateObject())
                values[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()!
                    : property.Value.GetRawText();
        }

        calls.Add(new InventoryCall(Name, values));
        var result = lookup(values);
        ElapsedMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return ValueTask.FromResult(result);
    }
}
