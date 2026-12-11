using System.Text.RegularExpressions;

namespace LfmInventory;

internal static class InventoryInput
{
    private const RegexOptions Matching = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public static (bool UsesSku, string? Clarification) Route(string prompt, IEnumerable<string> productNames)
    {
        var skus = Regex.Matches(prompt, @"\bP[0-9]{3}\b", Matching).Select(match => match.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var products = productNames.Count(name => Regex.IsMatch(prompt, $@"\b{Regex.Escape(name)}s?\b", Matching));
        var warehouses = Regex.Matches(prompt, @"\b(?:north|south)\b", Matching).Select(match => match.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();

        if (skus + products != 1)
            return (false, "Which product or SKU should I check?");
        if (warehouses != 1)
            return (false, "Which warehouse should I check?");

        return (skus == 1, null);
    }
}
