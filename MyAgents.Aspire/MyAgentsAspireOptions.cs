using System.Text.Json.Serialization.Metadata;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Chat;
using MyAgents.Runtime.Workers;

namespace MyAgents.Aspire;

/// <summary>Configuration options for <see cref="MyAgentsAspireHostBuilderExtensions.AddMyAgentsAspire"/>.</summary>
public sealed class MyAgentsAspireOptions
{
    /// <summary>Configuration section bound before invoking the configure callback. Defaults to <c>"MyAgents:Aspire"</c>.</summary>
    public string ConfigurationSectionName { get; set; } = "MyAgents:Aspire";

    /// <summary>Registers <see cref="AgentRunWorkerService"/> when <see langword="true"/>. Defaults to <see langword="true"/>.</summary>
    public bool EnableWorker { get; set; } = true;

    /// <summary>Registers <see cref="AgentRunSchedulerService"/> when <see langword="true"/>. Defaults to <see langword="true"/>.</summary>
    public bool EnableScheduler { get; set; } = true;

    /// <summary>Registers <c>PostgresSessionApprovalMemory</c> as <see cref="MyAgents.Core.ISessionApprovalMemory"/>. Defaults to <see langword="true"/>.</summary>
    public bool EnableSessionApprovals { get; set; } = true;

    /// <summary>Registers <c>PostgresModelRateLimiter</c> as <see cref="IModelRateLimiter"/>. Defaults to <see langword="false"/>.</summary>
    public bool EnableDistributedRateLimiting { get; set; }

    /// <summary>Shared requests-per-minute cap when <see cref="EnableDistributedRateLimiting"/> is <see langword="true"/>. Defaults to 120.</summary>
    public int DistributedRateLimitRequestsPerMinute { get; set; } = 120;

    /// <summary>Registers <c>AddMyAgentsChatRuntime</c> when <see langword="true"/>. Defaults to <see langword="false"/>.</summary>
    public bool EnableChatRuntime { get; set; }

    /// <summary>Ensures PostgreSQL schemas exist on host startup. Defaults to <see langword="true"/>.</summary>
    public bool EnsureSchemaOnStartup { get; set; } = true;

    /// <summary>Registers a PostgreSQL connectivity health check. Defaults to <see langword="true"/>.</summary>
    public bool EnableHealthChecks { get; set; } = true;

    /// <summary>Subscribes OpenTelemetry tracing and metrics to <c>MyAgentsTelemetry</c>. Defaults to <see langword="true"/>.</summary>
    public bool EnableTelemetry { get; set; } = true;

    /// <summary>
    /// Per-scope admission and lease concurrency limits for <c>PostgresAgentRunBackend</c>. Assign a new instance, for
    /// example <c>options.Backend = new() { MaxLeasedRunsPerScope = 4 }</c>.
    /// </summary>
    public AgentRunBackendOptions Backend
    {
        get;
        set => field = value ?? throw new ArgumentNullException(nameof(value));
    } = new();

    /// <summary>Optional callback to configure <see cref="AgentRunWorkerOptions"/>.</summary>
    public Action<AgentRunWorkerOptions>? ConfigureWorker { get; set; }

    /// <summary>Optional callback to configure <see cref="AgentRunSchedulerOptions"/>.</summary>
    public Action<AgentRunSchedulerOptions>? ConfigureScheduler { get; set; }

    /// <summary>Optional callback to configure <see cref="ChatClientRuntimeOptions"/> when <see cref="EnableChatRuntime"/> is <see langword="true"/>.</summary>
    public Action<ChatClientRuntimeOptions>? ConfigureChatRuntime { get; set; }

    /// <summary>Optional NativeAOT-safe <see cref="JsonTypeInfo{T}"/> for <see cref="AgentRunRecord"/>.</summary>
    public JsonTypeInfo<AgentRunRecord>? RecordTypeInfo { get; set; }

    /// <summary>Validates Aspire integration options eagerly at startup.</summary>
    public void Validate()
    {
        Backend.Validate();
        if (EnableDistributedRateLimiting)
            ArgumentOutOfRangeException.ThrowIfLessThan(DistributedRateLimitRequestsPerMinute, 1, nameof(DistributedRateLimitRequestsPerMinute));
    }
}
