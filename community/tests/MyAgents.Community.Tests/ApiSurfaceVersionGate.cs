namespace MyAgents.Community.Tests;

/// <summary>The smallest version step a change requires, per the repository versioning policy.</summary>
internal enum BumpKind
{
    Patch = 0,
    Minor = 1,
    Major = 2,
}

/// <summary>
/// Difference between the public API surface of a published release and the current build, measured from the approved
/// baseline files (RFC 0018).
/// </summary>
internal sealed record ApiSurfaceDelta(IReadOnlyList<string> Added, IReadOnlyList<string> Removed)
{
    public BumpKind RequiredBump =>
        Removed.Count > 0 ? BumpKind.Major
        : Added.Count > 0 ? BumpKind.Minor
        : BumpKind.Patch;
}

/// <summary>
/// The API surface delta and the declared target version must agree (RFC 0018).
/// </summary>
/// <remarks>
/// The existing policy test reads the changelog sections, so a release that adds public surface while writing no entry
/// looked identical to a release that changed nothing. This gate compares artifacts instead of prose: the approved
/// baselines at the published tag against the approved baselines now.
/// </remarks>
internal static class ApiSurfaceVersionGate
{
    /// <summary>
    /// Compares two baseline line sets. Blank lines and comments are not surface; everything else is compared verbatim,
    /// so a re-signed member appears as one removal and one addition.
    /// </summary>
    public static ApiSurfaceDelta Compare(IEnumerable<string> released, IEnumerable<string> current)
    {
        var releasedSet = Surface(released);
        var currentSet = Surface(current);

        var added = currentSet.Where(line => !releasedSet.Contains(line)).Order(StringComparer.Ordinal).ToList();
        var removed = releasedSet.Where(line => !currentSet.Contains(line)).Order(StringComparer.Ordinal).ToList();
        return new ApiSurfaceDelta(added, removed);
    }

    /// <summary>
    /// Returns <see langword="null"/> when the declared target version is justified, otherwise the reason it is not.
    /// </summary>
    /// <param name="published">Version users have today, from <c>SUPPORT.md</c>.</param>
    /// <param name="target">Version the changelog declares for <c>[Unreleased]</c>.</param>
    /// <param name="delta">Measured change since <paramref name="published"/>.</param>
    /// <param name="hasChangelogEntries">Whether <c>[Unreleased]</c> carries at least one bullet.</param>
    public static string? Verify(string published, string target, ApiSurfaceDelta delta, bool hasChangelogEntries = true)
    {
        var publishedVersion = Parse(published);
        var targetVersion = Parse(target);

        if (targetVersion <= publishedVersion)
        {
            return $"The changelog targets {target}, which does not move forward from the published {published}. " +
                   "[Unreleased] must declare the version this work will ship as.";
        }

        var actual = Classify(publishedVersion, targetVersion);
        if (actual < delta.RequiredBump)
        {
            return $"The changelog targets {target}, a {Name(actual)} bump from {published}, but the public API " +
                   $"delta needs a {Name(delta.RequiredBump)} bump " +
                   $"({delta.Added.Count} added, {delta.Removed.Count} removed). " +
                   Describe(delta) +
                   "Public API changes are measured from the approved baselines at the published tag, so this does not " +
                   "depend on whether an entry was written.";
        }

        if (!hasChangelogEntries && delta.RequiredBump != BumpKind.Patch)
        {
            return $"The changelog targets {target}, which needs a {Name(delta.RequiredBump)} bump, but [Unreleased] has no " +
                   "entry explaining what changed. Surface growth cannot go undocumented.";
        }

        // A patch target with no entries is the normal state immediately after a release, when [Unreleased] has been
        // reset to the next patch. Requiring an entry there would fail every commit between releases.
        return null;
    }

    /// <summary>Maps the target version to the versioning policy's bump kind.</summary>
    public static BumpKind Classify(Version from, Version to)
    {
        if (to.Major != from.Major)
            return BumpKind.Major;
        return to.Minor != from.Minor ? BumpKind.Minor : BumpKind.Patch;
    }

    public static Version Parse(string version) =>
        Version.Parse(version.Split('-')[0]);

    public static string Name(BumpKind kind) => kind switch
    {
        BumpKind.Major => "major",
        BumpKind.Minor => "minor",
        _ => "patch",
    };

    private static string Describe(ApiSurfaceDelta delta)
    {
        var parts = new List<string>();
        if (delta.Removed.Count > 0)
            parts.Add($"removed: {string.Join("; ", delta.Removed.Take(3))}{(delta.Removed.Count > 3 ? "; …" : string.Empty)}.");
        if (delta.Added.Count > 0)
            parts.Add($"added: {string.Join("; ", delta.Added.Take(3))}{(delta.Added.Count > 3 ? "; …" : string.Empty)}.");
        return parts.Count == 0 ? string.Empty : string.Join(" ", parts) + " ";
    }

    private static HashSet<string> Surface(IEnumerable<string> lines)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var trimmed = line.TrimEnd();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;

            set.Add(trimmed);
        }

        return set;
    }
}
