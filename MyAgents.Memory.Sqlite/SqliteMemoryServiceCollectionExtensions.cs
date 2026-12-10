using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyAgents.Core.Memory;

namespace MyAgents.Memory.Sqlite;

/// <summary>Registers <see cref="SqliteMemoryStore"/>.</summary>
public static class SqliteMemoryServiceCollectionExtensions
{
    /// <summary>
    /// Registers a durable SQLite-backed <see cref="SqliteMemoryStore"/> as both <see cref="IMemoryStore"/>
    /// and <see cref="IVectorMemoryStore"/>, along with hybrid memory retrieval.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionStringOrFilePath">SQLite database file path or connection string.</param>
    public static IServiceCollection AddSqliteMemoryStore(
        this IServiceCollection services,
        string connectionStringOrFilePath)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionStringOrFilePath);

        services.TryAddSingleton<SqliteMemoryStore>(sp =>
            new SqliteMemoryStore(
                connectionStringOrFilePath,
                sp.GetService<IEmbeddingGenerator<string, Embedding<float>>>()));
        services.TryAddSingleton<IMemoryStore>(sp => sp.GetRequiredService<SqliteMemoryStore>());
        services.TryAddSingleton<IVectorMemoryStore>(sp => sp.GetRequiredService<SqliteMemoryStore>());
        services.AddHybridMemoryRetrieval();

        return services;
    }
}
