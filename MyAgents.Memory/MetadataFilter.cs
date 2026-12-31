namespace MyAgents.Memory;

internal static class MetadataFilter
{
    public static bool Matches(
        IReadOnlyDictionary<string, string>? metadata,
        IReadOnlyDictionary<string, string>? filters)
    {
        if (filters is null || filters.Count == 0)
        {
            return true;
        }

        if (metadata is null)
        {
            return false;
        }

        foreach (var (key, value) in filters)
        {
            if (!TryGetValue(metadata, key, out var existing) ||
                !string.Equals(existing, value, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryGetValue(
        IReadOnlyDictionary<string, string> metadata,
        string key,
        out string? value)
    {
        if (metadata.TryGetValue(key, out value))
        {
            return true;
        }

        foreach (var pair in metadata)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }

        value = null;
        return false;
    }
}
