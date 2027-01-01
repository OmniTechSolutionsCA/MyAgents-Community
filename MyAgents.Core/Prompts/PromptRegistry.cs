using System.Text.RegularExpressions;

namespace MyAgents.Core.Prompts;

/// <summary>
/// A versioned, parameterized prompt template.
/// </summary>
/// <param name="Name">Unique template name (e.g., "system.researcher").</param>
/// <param name="Version">Semantic version string (e.g., "1.0", "2.1").</param>
/// <param name="Template">
/// Template text. Use <c>{VariableName}</c> placeholders for substitution via
/// <see cref="IPromptTemplate.Render"/>.
/// </param>
/// <param name="Description">Optional human-readable description of the template's purpose.</param>
public sealed record PromptTemplateDefinition(
    string Name,
    string Version,
    string Template,
    string? Description = null);

/// <summary>
/// A resolved, renderable prompt template.
/// Obtained from <see cref="PromptRegistry"/> via <see cref="PromptRegistry.Get"/> or
/// <see cref="PromptRegistry.GetLatest"/>.
/// </summary>
public interface IPromptTemplate
{
    /// <summary>Template name.</summary>
    string Name { get; }

    /// <summary>Template version.</summary>
    string Version { get; }

    /// <summary>
    /// Renders the template by substituting <paramref name="variables"/> into
    /// <c>{VariableName}</c> placeholders (case-sensitive).
    /// Missing keys are left as-is in the output.
    /// </summary>
    string Render(IReadOnlyDictionary<string, string>? variables = null);
}

/// <summary>
/// Registry for versioned prompt templates.
/// Register templates at startup; look them up by name + optional version at call time.
/// </summary>
public sealed class PromptRegistry
{
    // Key: (name, version)
    private readonly Dictionary<(string Name, string Version), IPromptTemplate> _templates = new();

    /// <summary>
    /// Registers a prompt template. If a template with the same name + version already exists
    /// it is silently replaced (last-write-wins — useful for test overrides).
    /// </summary>
    public PromptRegistry Register(PromptTemplateDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Version);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Template);

        _templates[(definition.Name, definition.Version)] = new DefaultPromptTemplate(definition);
        return this;
    }

    /// <summary>
    /// Retrieves a specific version of a template.
    /// </summary>
    /// <exception cref="KeyNotFoundException">When the name+version combination is not registered.</exception>
    public IPromptTemplate Get(string name, string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);

        if (_templates.TryGetValue((name, version), out var t))
            return t;

        throw new KeyNotFoundException($"Prompt template '{name}' v{version} is not registered.");
    }

    /// <summary>
    /// Returns the most recently registered version for the given name, using
    /// <see cref="Version"/> string comparison. Returns null if no template with that
    /// name is registered.
    /// </summary>
    public IPromptTemplate? GetLatest(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return _templates
            .Where(kv => kv.Key.Name == name)
            .OrderByDescending(kv => ParseVersion(kv.Key.Version))
            .Select(kv => kv.Value)
            .FirstOrDefault();
    }

    /// <summary>Returns true if the given name + version is registered.</summary>
    public bool Contains(string name, string version)
        => _templates.ContainsKey((name, version));

    /// <summary>Returns all registered template definitions, ordered by name then version.</summary>
    public IReadOnlyList<IPromptTemplate> All()
        => _templates.Values
            .OrderBy(t => t.Name)
            .ThenByDescending(t => ParseVersion(t.Version))
            .ToList();

    private static SemanticVersion ParseVersion(string v) => SemanticVersion.Parse(v);

    private sealed class SemanticVersion : IComparable<SemanticVersion>
    {
        private readonly int _major;
        private readonly int _minor;
        private readonly int _patch;
        private readonly string[] _prerelease;

        private SemanticVersion(int major, int minor, int patch, string[] prerelease)
        {
            _major = major;
            _minor = minor;
            _patch = patch;
            _prerelease = prerelease;
        }

        public static SemanticVersion Parse(string value)
        {
            var version = value.Trim();
            var buildIndex = version.IndexOf('+', StringComparison.Ordinal);
            if (buildIndex >= 0)
            {
                version = version[..buildIndex];
            }

            var prereleaseIndex = version.IndexOf('-', StringComparison.Ordinal);
            var core = prereleaseIndex >= 0 ? version[..prereleaseIndex] : version;
            var prerelease = prereleaseIndex >= 0
                ? version[(prereleaseIndex + 1)..].Split('.', StringSplitOptions.RemoveEmptyEntries)
                : [];

            var parts = core.Split('.');
            return new SemanticVersion(
                ParsePart(parts, 0),
                ParsePart(parts, 1),
                ParsePart(parts, 2),
                prerelease);
        }

        public int CompareTo(SemanticVersion? other)
        {
            if (other is null)
            {
                return 1;
            }

            var coreComparison = _major.CompareTo(other._major);
            if (coreComparison != 0) return coreComparison;
            coreComparison = _minor.CompareTo(other._minor);
            if (coreComparison != 0) return coreComparison;
            coreComparison = _patch.CompareTo(other._patch);
            if (coreComparison != 0) return coreComparison;

            if (_prerelease.Length == 0 || other._prerelease.Length == 0)
            {
                return _prerelease.Length == other._prerelease.Length ? 0 : _prerelease.Length == 0 ? 1 : -1;
            }

            var count = Math.Min(_prerelease.Length, other._prerelease.Length);
            for (var i = 0; i < count; i++)
            {
                var left = _prerelease[i];
                var right = other._prerelease[i];
                var leftNumeric = int.TryParse(left, out var leftNumber);
                var rightNumeric = int.TryParse(right, out var rightNumber);

                int comparison;
                if (leftNumeric && rightNumeric)
                {
                    comparison = leftNumber.CompareTo(rightNumber);
                }
                else if (leftNumeric != rightNumeric)
                {
                    comparison = leftNumeric ? -1 : 1;
                }
                else
                {
                    comparison = string.Compare(left, right, StringComparison.Ordinal);
                }

                if (comparison != 0)
                {
                    return comparison;
                }
            }

            return _prerelease.Length.CompareTo(other._prerelease.Length);
        }

        private static int ParsePart(string[] parts, int index) =>
            index < parts.Length && int.TryParse(parts[index], out var value) ? value : 0;
    }

    // ── Default implementation ─────────────────────────────────────────────

    private sealed class DefaultPromptTemplate : IPromptTemplate
    {
        // Single-pass placeholder scan: only placeholders present in the original template are
        // substituted, so a variable's value is never re-expanded (values may contain "{key}").
        private static readonly Regex PlaceholderRegex = new(@"\{([^{}]+)\}", RegexOptions.Compiled);

        private readonly PromptTemplateDefinition _def;

        public DefaultPromptTemplate(PromptTemplateDefinition def) => _def = def;

        public string Name => _def.Name;
        public string Version => _def.Version;

        public string Render(IReadOnlyDictionary<string, string>? variables = null)
        {
            if (variables is null or { Count: 0 })
                return _def.Template;

            return PlaceholderRegex.Replace(_def.Template, match =>
                variables.TryGetValue(match.Groups[1].Value, out var value)
                    ? value
                    : match.Value);
        }
    }
}
