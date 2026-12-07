using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Security;
using MyAgents.Runtime.Chat;
using MyAgents.Runtime.Workers;
using MyAgents.Runtime.Workers.Postgres;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace MyAgents.Aspire;

/// <summary>
/// .NET Aspire host builder extensions for wiring the MyAgents durable execution runtime,
/// UTC scheduler, PostgreSQL persistence, session approvals, distributed rate limiting,
/// chat runtime, health checks, and OpenTelemetry dashboard telemetry.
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
        BindFromConfiguration(builder.Configuration.GetSection(options.ConfigurationSectionName), options);
        configure?.Invoke(options);
        options.Validate();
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
        builder.Services.AddSingleton<IAgentRunControlPlane>(sp => sp.GetRequiredService<PostgresAgentRunBackend>());
        builder.Services.TryAddSingleton<IAgentTenantContextAccessor, AsyncLocalAgentTenantContextAccessor>();

        builder.Services.AddSingleton(sp =>
            new PostgresAgentScheduleStore(
                dataSource,
                sp.GetService<TimeProvider>()));
        builder.Services.AddSingleton<IAgentScheduleStore>(sp => sp.GetRequiredService<PostgresAgentScheduleStore>());

        if (options.EnableSessionApprovals)
        {
            builder.Services.AddSingleton(_ => new PostgresSessionApprovalMemory(dataSource));
            builder.Services.AddSingleton<ISessionApprovalMemory>(sp => sp.GetRequiredService<PostgresSessionApprovalMemory>());
        }

        if (options.EnableDistributedRateLimiting)
        {
            var rpm = options.DistributedRateLimitRequestsPerMinute;
            builder.Services.AddSingleton(_ => new PostgresModelRateLimiter(dataSource, rpm));
            builder.Services.AddSingleton<IModelRateLimiter>(sp => sp.GetRequiredService<PostgresModelRateLimiter>());
        }

        if (options.EnableChatRuntime)
        {
            builder.Services.AddMyAgentsChatRuntime(options.ConfigureChatRuntime);
        }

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

    private static void BindFromConfiguration(IConfigurationSection section, MyAgentsAspireOptions options)
    {
        if (!section.Exists())
            return;

        if (bool.TryParse(section[nameof(MyAgentsAspireOptions.EnableWorker)], out var enableWorker))
            options.EnableWorker = enableWorker;
        if (bool.TryParse(section[nameof(MyAgentsAspireOptions.EnableScheduler)], out var enableScheduler))
            options.EnableScheduler = enableScheduler;
        if (bool.TryParse(section[nameof(MyAgentsAspireOptions.EnableSessionApprovals)], out var enableApprovals))
            options.EnableSessionApprovals = enableApprovals;
        if (bool.TryParse(section[nameof(MyAgentsAspireOptions.EnableDistributedRateLimiting)], out var enableRateLimit))
            options.EnableDistributedRateLimiting = enableRateLimit;
        if (int.TryParse(section[nameof(MyAgentsAspireOptions.DistributedRateLimitRequestsPerMinute)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rpm))
            options.DistributedRateLimitRequestsPerMinute = rpm;
        if (bool.TryParse(section[nameof(MyAgentsAspireOptions.EnableChatRuntime)], out var enableChat))
            options.EnableChatRuntime = enableChat;
        if (bool.TryParse(section[nameof(MyAgentsAspireOptions.EnsureSchemaOnStartup)], out var ensureSchema))
            options.EnsureSchemaOnStartup = ensureSchema;
        if (bool.TryParse(section[nameof(MyAgentsAspireOptions.EnableHealthChecks)], out var enableHealth))
            options.EnableHealthChecks = enableHealth;
        if (bool.TryParse(section[nameof(MyAgentsAspireOptions.EnableTelemetry)], out var enableTelemetry))
            options.EnableTelemetry = enableTelemetry;
    }

    private sealed class PostgresSchemaInitializerService(
        PostgresAgentRunBackend runBackend,
        PostgresAgentScheduleStore scheduleStore,
        PostgresSessionApprovalMemory? approvalMemory = null,
        PostgresModelRateLimiter? rateLimiter = null) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await runBackend.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
            await scheduleStore.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
            if (approvalMemory is not null)
                await approvalMemory.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
            if (rateLimiter is not null)
                await rateLimiter.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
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
