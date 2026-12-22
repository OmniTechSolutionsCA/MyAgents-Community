using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyAgents.Core.Environments;

namespace MyAgents.Runtime.Workers;

/// <summary>Fluent registration for execution environment support on the hosted run worker (RFC 0019 §5.3).</summary>
public sealed class ExecutionEnvironmentBuilder
{
    internal ExecutionEnvironmentBuilder(IServiceCollection services, ExecutionEnvironmentOptions options)
    {
        Services = services;
        Options = options;
    }

    internal IServiceCollection Services { get; }

    internal ExecutionEnvironmentOptions Options { get; }

    /// <summary>Capture policy for turn checkpoints. Defaults to <see cref="EnvironmentCapturePolicy.OnSuspend"/>.</summary>
    public EnvironmentCapturePolicy CapturePolicy
    {
        get => Options.CapturePolicy;
        set => Options.CapturePolicy = value;
    }

    /// <summary>Action applied when a run pauses for input. Defaults to <see cref="EnvironmentSuspendPolicy.CaptureAndRelease"/>.</summary>
    public EnvironmentSuspendPolicy SuspendPolicy
    {
        get => Options.SuspendPolicy;
        set => Options.SuspendPolicy = value;
    }

    /// <summary>Action applied when a run reaches a terminal state. Defaults to <see cref="EnvironmentTerminalPolicy.Release"/>.</summary>
    public EnvironmentTerminalPolicy TerminalPolicy
    {
        get => Options.TerminalPolicy;
        set => Options.TerminalPolicy = value;
    }

    /// <summary>How long <see cref="EnvironmentTerminalPolicy.Retain"/> keeps an environment.</summary>
    public TimeSpan RetainedDuration
    {
        get => Options.RetainedDuration;
        set => Options.RetainedDuration = value;
    }

    /// <summary>Environment spec acquired when a run first asks for its environment.</summary>
    public EnvironmentSpec? Spec
    {
        get => Options.Spec;
        set => Options.Spec = value;
    }

    /// <summary>Minimum isolation required before agent-issued commands run. Defaults to <see cref="EnvironmentIsolation.Container"/>.</summary>
    public EnvironmentIsolation MinimumIsolationForCommands
    {
        get => Options.MinimumIsolationForCommands;
        set => Options.MinimumIsolationForCommands = value;
    }

    /// <summary>Explicitly permits commands in environments below <see cref="MinimumIsolationForCommands"/>.</summary>
    public bool AllowUnisolatedCommands
    {
        get => Options.AllowUnisolatedCommands;
        set => Options.AllowUnisolatedCommands = value;
    }

    /// <summary>Uses <typeparamref name="TStore"/> as the durable binding store, replacing any earlier store registration.</summary>
    public ExecutionEnvironmentBuilder UseStore<TStore>() where TStore : class, IExecutionEnvironmentStore
    {
        Services.RemoveAll<IExecutionEnvironmentStore>();
        Services.AddSingleton<IExecutionEnvironmentStore, TStore>();
        return this;
    }

    /// <summary>Uses the supplied store instance.</summary>
    public ExecutionEnvironmentBuilder UseStore(IExecutionEnvironmentStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        Services.RemoveAll<IExecutionEnvironmentStore>();
        Services.AddSingleton(store);
        return this;
    }

    /// <summary>Registers a provider type. The provider is resolved from dependency injection when the coordinator is built.</summary>
    public ExecutionEnvironmentBuilder AddProvider<TProvider>() where TProvider : class, IExecutionEnvironmentProvider
    {
        Services.AddSingleton<IExecutionEnvironmentProvider, TProvider>();
        return this;
    }

    /// <summary>Registers a provider instance.</summary>
    public ExecutionEnvironmentBuilder AddProvider(IExecutionEnvironmentProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Services.AddSingleton(provider);
        return this;
    }

    /// <summary>Sets the environment spec acquired when a run first asks for its environment.</summary>
    public ExecutionEnvironmentBuilder UseSpec(EnvironmentSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.ProviderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.Template);
        Options.Spec = spec;
        return this;
    }

    /// <summary>Sets the environment spec from a provider ID and template.</summary>
    public ExecutionEnvironmentBuilder UseSpec(
        string providerId,
        string template,
        IReadOnlyDictionary<string, string>? options = null)
        => UseSpec(new EnvironmentSpec(providerId, template, options));

    /// <summary>Sets the turn capture policy.</summary>
    public ExecutionEnvironmentBuilder UseCapturePolicy(EnvironmentCapturePolicy policy)
    {
        Options.CapturePolicy = policy;
        return this;
    }

    /// <summary>Sets the waiting-for-input suspend policy.</summary>
    public ExecutionEnvironmentBuilder UseSuspendPolicy(EnvironmentSuspendPolicy policy)
    {
        Options.SuspendPolicy = policy;
        return this;
    }

    /// <summary>Sets the terminal policy.</summary>
    public ExecutionEnvironmentBuilder UseTerminalPolicy(EnvironmentTerminalPolicy policy)
    {
        Options.TerminalPolicy = policy;
        return this;
    }
}

/// <summary>Dependency-injection registration for durable execution environments.</summary>
public static class ExecutionEnvironmentServiceCollectionExtensions
{
    /// <summary>
    /// Adds execution environment coordination, its ambient context, and the orphan reaper to the run worker.
    /// </summary>
    public static IServiceCollection AddExecutionEnvironments(
        this IServiceCollection services,
        Action<ExecutionEnvironmentBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new ExecutionEnvironmentOptions();
        var builder = new ExecutionEnvironmentBuilder(services, options);
        configure(builder);
        options.Validate();

        services.RemoveAll<ExecutionEnvironmentOptions>();
        services.RemoveAll<IOptions<ExecutionEnvironmentOptions>>();
        services.AddSingleton(options);
        services.AddSingleton<IOptions<ExecutionEnvironmentOptions>>(new OptionsWrapper<ExecutionEnvironmentOptions>(options));
        services.TryAddSingleton<IExecutionEnvironmentStore>(new InMemoryExecutionEnvironmentStore());
        services.TryAddSingleton<ExecutionEnvironmentCoordinator>();
        services.AddHostedService<ExecutionEnvironmentReaper>();
        return services;
    }
}
