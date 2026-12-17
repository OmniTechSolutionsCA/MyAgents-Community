namespace MyAgents.Core.Environments;

/// <summary>What to acquire: the provider, the provider's template or image, and provider-specific options.</summary>
/// <param name="ProviderId">The <see cref="IExecutionEnvironmentProvider.ProviderId"/> that acquires the environment.</param>
/// <param name="Template">Provider-defined template, image, or base the environment starts from.</param>
/// <param name="Options">Provider-specific settings. MAC passes them through without reading them.</param>
public sealed record EnvironmentSpec(
    string ProviderId,
    string Template,
    IReadOnlyDictionary<string, string>? Options = null);
