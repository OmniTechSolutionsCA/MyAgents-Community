namespace MyAgents.Core.Environments;

/// <summary>Typed access to <see cref="IExecutionEnvironment.GetService"/>.</summary>
public static class ExecutionEnvironmentExtensions
{
    /// <summary>Returns the feature of type <typeparamref name="T"/>, or <see langword="null"/> when there is none.</summary>
    public static T? GetService<T>(this IExecutionEnvironment environment, object? serviceKey = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(environment);
        return environment.GetService(typeof(T), serviceKey) as T;
    }

    /// <summary>Returns the feature of type <typeparamref name="T"/>.</summary>
    /// <exception cref="InvalidOperationException">The environment has no feature of that type.</exception>
    public static T GetRequiredService<T>(this IExecutionEnvironment environment, object? serviceKey = null)
        where T : class
        => environment.GetService<T>(serviceKey)
            ?? throw new InvalidOperationException(
                $"The execution environment from provider '{environment.ProviderId}' does not provide {typeof(T).Name}.");
}
