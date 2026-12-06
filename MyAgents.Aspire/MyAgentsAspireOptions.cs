using System.Text.Json.Serialization.Metadata;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;

namespace MyAgents.Aspire;

/// <summary>Configuration options for <see cref="MyAgentsAspireHostBuilderExtensions.AddMyAgentsAspire"/>.</summary>
public sealed class MyAgentsAspireOptions
{
    /// <summary>Registers <see cref="AgentRunWorkerService"/> when <see langword="true"/>. Defaults to <see langword="true"/>.</summary>
    public bool EnableWorker { get; set; } = true;

    /// <summary>Registers <see cref="AgentRunSchedulerService"/> when <see langword="true"/>. Defaults to <see langword="true"/>.</summary>
    public bool EnableScheduler { get; set; } = true;

    /// <summary>Ensures PostgreSQL run and schedule schemas exist on host startup. Defaults to <see langword="true"/>.</summary>
    public bool EnsureSchemaOnStartup { get; set; } = true;

    /// <summary>Registers a PostgreSQL connectivity health check. Defaults to <see langword="true"/>.</summary>
    public bool EnableHealthChecks { get; set; } = true;

    /// <summary>Subscribes OpenTelemetry tracing and metrics to <c>MyAgentsTelemetry</c>. Defaults to <see langword="true"/>.</summary>
    public bool EnableTelemetry { get; set; } = true;

    /// <summary>Per-scope admission and lease concurrency limits for <c>PostgresAgentRunBackend</c>.</summary>
    public AgentRunBackendOptions Backend { get; } = new();

    /// <summary>Optional callback to configure <see cref="AgentRunWorkerOptions"/>.</summary>
    public Action<AgentRunWorkerOptions>? ConfigureWorker { get; set; }

    /// <summary>Optional callback to configure <see cref="AgentRunSchedulerOptions"/>.</summary>
    public Action<AgentRunSchedulerOptions>? ConfigureScheduler { get; set; }

    /// <summary>Optional NativeAOT-safe <see cref="JsonTypeInfo{T}"/> for <see cref="AgentRunRecord"/>.</summary>
    public JsonTypeInfo<AgentRunRecord>? RecordTypeInfo { get; set; }
}
