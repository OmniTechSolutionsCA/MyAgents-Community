using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Core;
using MyAgents.Core.Execution;
using Npgsql;

namespace MyAgents.Runtime.Workers.Postgres;

/// <summary>
/// Dependency injection helpers for registering PostgreSQL-backed worker persistence.
/// </summary>
public static class PostgresWorkerServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="PostgresSessionApprovalMemory"/> as the <see cref="ISessionApprovalMemory"/> implementation.
    /// </summary>
    public static IServiceCollection AddMyAgentsPostgresSessionApprovalMemory(
        this IServiceCollection services,
        string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        services.AddSingleton<ISessionApprovalMemory>(_ => new PostgresSessionApprovalMemory(connectionString));
        return services;
    }

    /// <summary>
    /// Registers <see cref="PostgresSessionApprovalMemory"/> using an existing <see cref="NpgsqlDataSource"/>.
    /// </summary>
    public static IServiceCollection AddMyAgentsPostgresSessionApprovalMemory(
        this IServiceCollection services,
        NpgsqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dataSource);

        services.AddSingleton<ISessionApprovalMemory>(_ => new PostgresSessionApprovalMemory(dataSource));
        return services;
    }

    /// <summary>
    /// Registers <see cref="PostgresAgentRunBackend"/> as the <see cref="IAgentRunBackend"/> implementation.
    /// </summary>
    public static IServiceCollection AddMyAgentsPostgresRunBackend(
        this IServiceCollection services,
        string connectionString,
        JsonTypeInfo<AgentRunRecord> recordTypeInfo)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(recordTypeInfo);

        services.AddSingleton<IAgentRunBackend>(_ => new PostgresAgentRunBackend(connectionString, recordTypeInfo));
        return services;
    }

    /// <summary>
    /// Registers <see cref="PostgresModelRateLimiter"/> as the <see cref="IModelRateLimiter"/> implementation.
    /// </summary>
    public static IServiceCollection AddMyAgentsPostgresModelRateLimiter(
        this IServiceCollection services,
        string connectionString,
        int requestsPerMinute = 120)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestsPerMinute);

        services.AddSingleton<IModelRateLimiter>(_ => new PostgresModelRateLimiter(connectionString, requestsPerMinute));
        return services;
    }
}
