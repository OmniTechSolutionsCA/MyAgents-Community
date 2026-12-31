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

        // A1: a second call must not duplicate registrations or leak another data source.
        if (builder.Services.Any(static descriptor => descriptor.ServiceType == typeof(AspireRegistrationMarker)))
            return builder;

        var options = new MyAgentsAspireOptions();
        var defaultSectionName = options.ConfigurationSectionName;

        // A1: run the caller's delegate first so it can choose the configuration section, then let configuration fill
        // in values, then re-apply the delegate only when it moved the section (otherwise it runs exactly once).
        configure?.Invoke(options);
        BindFromConfiguration(builder.Configuration.GetSection(options.ConfigurationSectionName), options);
        if (!string.Equals(options.ConfigurationSectionName, defaultSectionName, StringComparison.Ordinal))
            configure?.Invoke(options);

        options.Validate();

        var connectionString = builder.Configuration.GetConnectionString(connectionName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Connection string '{connectionName}' was not found. Ensure the Aspire AppHost calls .WithReference(...) for '{connectionName}'.");
        }

        var recordTypeInfo = options.RecordTypeInfo
#if NET11_0_OR_GREATER
            ?? s_defaultJsonOptions.GetTypeInfo<AgentRunRecord>();
#else
            ?? (JsonTypeInfo<AgentRunRecord>)s_defaultJsonOptions.GetTypeInfo(typeof(AgentRunRecord));
#endif

        builder.Services.AddSingleton(new AspireRegistrationMarker());

        // A1: the provider owns the data source, so it is disposed with the container. Registering a factory (rather
        // than an instance) also avoids creating one in a host that is never built.
        builder.Services.TryAddSingleton(_ => NpgsqlDataSource.Create(connectionString));
        builder.Services.TryAddSingleton(sp =>
            new PostgresAgentRunBackend(
                sp.GetRequiredService<NpgsqlDataSource>(),
                recordTypeInfo,
                sp.GetService<TimeProvider>(),
                options.Backend));
        builder.Services.TryAddSingleton<IAgentRunBackend>(sp => sp.GetRequiredService<PostgresAgentRunBackend>());
        builder.Services.TryAddSingleton<IAgentRunControlPlane>(sp => sp.GetRequiredService<PostgresAgentRunBackend>());
        builder.Services.TryAddSingleton<IAgentTenantContextAccessor, AsyncLocalAgentTenantContextAccessor>();

        builder.Services.TryAddSingleton(sp =>
            new PostgresAgentScheduleStore(
                sp.GetRequiredService<NpgsqlDataSource>(),
                sp.GetService<TimeProvider>()));
        builder.Services.TryAddSingleton<IAgentScheduleStore>(sp => sp.GetRequiredService<PostgresAgentScheduleStore>());

        if (options.EnableSessionApprovals)
        {
            builder.Services.TryAddSingleton(sp => new PostgresSessionApprovalMemory(sp.GetRequiredService<NpgsqlDataSource>()));
            builder.Services.TryAddSingleton<ISessionApprovalMemory>(sp => sp.GetRequiredService<PostgresSessionApprovalMemory>());
        }

        if (options.EnableDistributedRateLimiting)
        {
            var rpm = options.DistributedRateLimitRequestsPerMinute;
            builder.Services.TryAddSingleton(sp => new PostgresModelRateLimiter(sp.GetRequiredService<NpgsqlDataSource>(), rpm));
            builder.Services.TryAddSingleton<IModelRateLimiter>(sp => sp.GetRequiredService<PostgresModelRateLimiter>());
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
            // A1: the check resolves the container-owned data source instead of capturing an unowned instance.
            builder.Services.TryAddSingleton<PostgresConnectivityHealthCheck>();
            builder.Services.AddHealthChecks()
                .AddCheck<PostgresConnectivityHealthCheck>("myagents-postgres");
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

        options.EnableWorker = ReadBool(section, nameof(MyAgentsAspireOptions.EnableWorker), options.EnableWorker);
        options.EnableScheduler = ReadBool(section, nameof(MyAgentsAspireOptions.EnableScheduler), options.EnableScheduler);
        options.EnableSessionApprovals = ReadBool(section, nameof(MyAgentsAspireOptions.EnableSessionApprovals), options.EnableSessionApprovals);
        options.EnableDistributedRateLimiting = ReadBool(section, nameof(MyAgentsAspireOptions.EnableDistributedRateLimiting), options.EnableDistributedRateLimiting);
        options.DistributedRateLimitRequestsPerMinute = ReadInt(
            section,
            nameof(MyAgentsAspireOptions.DistributedRateLimitRequestsPerMinute),
            options.DistributedRateLimitRequestsPerMinute);
        options.EnableChatRuntime = ReadBool(section, nameof(MyAgentsAspireOptions.EnableChatRuntime), options.EnableChatRuntime);
        options.EnsureSchemaOnStartup = ReadBool(section, nameof(MyAgentsAspireOptions.EnsureSchemaOnStartup), options.EnsureSchemaOnStartup);
        options.EnableHealthChecks = ReadBool(section, nameof(MyAgentsAspireOptions.EnableHealthChecks), options.EnableHealthChecks);
        options.EnableTelemetry = ReadBool(section, nameof(MyAgentsAspireOptions.EnableTelemetry), options.EnableTelemetry);
    }

    /// <summary>A1: an unparsable value fails startup instead of silently keeping the default.</summary>
    private static bool ReadBool(IConfigurationSection section, string key, bool fallback)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        return bool.TryParse(raw, out var value)
            ? value
            : throw new InvalidOperationException(
                $"Configuration value '{section.Path}:{key}' must be 'true' or 'false', but was '{raw}'.");
    }

    private static int ReadInt(IConfigurationSection section, string key, int fallback)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidOperationException(
                $"Configuration value '{section.Path}:{key}' must be an integer, but was '{raw}'.");
    }

    /// <summary>Marks a host as already configured, so a repeated <c>AddMyAgentsAspire</c> call is a no-op.</summary>
    private sealed class AspireRegistrationMarker;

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
