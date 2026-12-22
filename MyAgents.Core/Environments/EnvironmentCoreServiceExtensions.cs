using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyAgents.Core.Environments;
using MyAgents.Core.Tools;

namespace MyAgents.Core;

/// <summary>Service registration helpers for execution environment operations.</summary>
public static class EnvironmentCoreServiceExtensions
{
    /// <summary>
    /// Routes <see cref="IProcessRunner"/> calls into the ambient execution environment (RFC 0020 §5.8). Pass
    /// <paramref name="fallbackToHost"/> to allow calls without an ambient environment to reach the host process runner.
    /// </summary>
    public static IServiceCollection UseEnvironmentProcessRunner(
        this IServiceCollection services,
        bool fallbackToHost = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        var previous = services.LastOrDefault(static descriptor => descriptor.ServiceType == typeof(IProcessRunner));
        services.RemoveAll<IProcessRunner>();
        services.AddSingleton<IProcessRunner>(provider =>
            new EnvironmentProcessRunner(fallbackToHost, Resolve<IProcessRunner>(provider, previous)));
        return services;
    }

    internal static T? Resolve<T>(IServiceProvider provider, ServiceDescriptor? descriptor) where T : class
    {
        if (descriptor is null)
            return null;
        if (descriptor.ImplementationInstance is T instance)
            return instance;
        if (descriptor.ImplementationFactory is not null)
            return descriptor.ImplementationFactory(provider) as T;
        if (descriptor.ImplementationType is not null)
            return ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType) as T;
        return null;
    }
}
