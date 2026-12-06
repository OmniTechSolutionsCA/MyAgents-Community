using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using MyAgents.Runtime.Workers.Postgres;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace MyAgents.Aspire;

/// <summary>
/// .NET Aspire host builder extensions for wiring the MyAgents durable execution runtime,
/// UTC scheduler, PostgreSQL persistence, health checks, and OpenTelemetry dashboard telemetry.
/// </summary>
public static class MyAgentsAspireHostBuilderExtensions
{
    private static readonly JsonSerializerOptions s_defaultJsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    /// <summary>
    /// Registers the MyAgents Community durable execution runtime backed by an Aspire-provisioned
    /// PostgreSQL connection string (<c>ConnectionStrings:{connectionName}</c>).
    /// </summary>
    public static IHostApplicationBuilder AddMyAgentsAspire(
        this IHostApplicationBuilder builder,
        string connectionName,
        Action<MyAgentsAspireOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionName);

        var options = new MyAgentsAspireOptions();
        configure?.Invoke(options);
        options.Backend.Validate();

        var connectionString = builder.Configuration.GetConnectionString(connectionName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Connection string '{connectionName}' was not found. Ensure the Aspire AppHost calls .WithReference(...) for '{connectionName}'.");
        }

        var recordTypeInfo = options.RecordTypeInfo
            ?? (JsonTypeInfo<AgentRunRecord>)s_defaultJsonOptions.GetTypeInfo(typeof(AgentRunRecord));

        var dataSource = NpgsqlDataSource.Create(connectionString);
        builder.Services.AddSingleton(dataSource);
        builder.Services.AddSingleton(sp =>
            new PostgresAgentRunBackend(
                dataSource,
                recordTypeInfo,
                sp.GetService<TimeProvider>(),
                options.Backend));
        builder.Services.AddSingleton<IAgentRunBackend>(sp => sp.GetRequiredService<PostgresAgentRunBackend>());

        builder.Services.AddSingleton(sp =>
            new PostgresAgentScheduleStore(
                dataSource,
                sp.GetService<TimeProvider>()));
        builder.Services.AddSingleton<IAgentScheduleStore>(sp => sp.GetRequiredService<PostgresAgentScheduleStore>());

        if (options.EnsureSchemaOnStartup)
        {
            builder.Services.AddHostedService<PostgresSchemaInitializerService>();
        }

        if (options.EnableWorker)
        {
            builder.Services.AddMyAgentsRunWorker(options.ConfigureWorker);
        }

        if (options.EnableScheduler)
        {
            builder.Services.AddMyAgentsRunScheduler(options.ConfigureScheduler);
        }

        if (options.EnableHealthChecks)
        {
            builder.Services.AddHealthChecks()
                .AddCheck("myagents-postgres", new PostgresConnectivityHealthCheck(dataSource));
        }

        if (options.EnableTelemetry)
        {
            builder.Services.AddOpenTelemetry()
                .WithTracing(tracing => tracing.AddSource(MyAgentsTelemetry.ActivitySourceName))
                .WithMetrics(metrics => metrics.AddMeter(MyAgentsTelemetry.MeterName));
        }

        return builder;
    }

    private sealed class PostgresSchemaInitializerService(
        PostgresAgentRunBackend runBackend,
        PostgresAgentScheduleStore scheduleStore) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await runBackend.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
            await scheduleStore.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class PostgresConnectivityHealthCheck(NpgsqlDataSource dataSource) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(
            HealthCheckContext context,
            CancellationToken cancellationToken = default)
        {
            try
            {
                await using var cmd = dataSource.CreateCommand("SELECT 1;");
                await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return HealthCheckResult.Healthy("MyAgents PostgreSQL connection is healthy.");
            }
            catch (Exception ex)
            {
                return HealthCheckResult.Unhealthy("MyAgents PostgreSQL health check failed.", ex);
            }
        }
    }
}
