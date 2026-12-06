using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using MyAgents.Runtime.Workers.Postgres;

namespace SelfHostedPostgres;

internal static class Program
{
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    public static async Task Main(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("MYAGENTS_POSTGRES_CONNECTION")
            ?? "Host=localhost;Port=5432;Database=myagents;Username=myagents;Password=myagents_dev_password";

        var recordTypeInfo = s_jsonOptions.GetTypeInfo<AgentRunRecord>();
        var runBackend = new PostgresAgentRunBackend(
            connectionString,
            recordTypeInfo,
            options: new AgentRunBackendOptions
            {
                MaxLeasedRunsPerScope = 2,
                MaxOutstandingRunsPerScope = 50
            });
        var scheduleStore = new PostgresAgentScheduleStore(connectionString);

        await runBackend.EnsureSchemaAsync();
        await scheduleStore.EnsureSchemaAsync();

        // Register a recurring UTC schedule and submit a tenant-scoped durable run
        var tenantRuns = new TenantScopedRunBackend(runBackend, "acme-corp");
        var tenantSchedules = new TenantScopedScheduleStore(scheduleStore, "acme-corp");

        await tenantSchedules.UpsertAsync(new AgentScheduleDefinition(
            ScheduleId: "acme-heartbeat",
            CronExpression: "*/5 * * * *",
            HandlerId: EchoRunHandler.StableHandlerId,
            InputJson: """{"source":"schedule"}"""));

        var submission = await tenantRuns.SubmitAsync(new AgentRunRequest(
            HandlerId: EchoRunHandler.StableHandlerId,
            InputJson: """{"message":"Hello from self-hosted Postgres!"}""",
            IdempotencyKey: "demo-initial-run"));

        Console.WriteLine($"Submitted durable run {submission.RunId} (deduplicated={submission.WasDeduplicated}).");

        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddSingleton<IAgentRunBackend>(runBackend);
        builder.Services.AddSingleton<IAgentScheduleStore>(scheduleStore);
        builder.Services.AddSingleton<IAgentRunHandler, EchoRunHandler>();
        builder.Services.AddMyAgentsRunWorker(opts =>
        {
            opts.WorkerId = Environment.MachineName;
            opts.MaxConcurrentRuns = 2;
        });
        builder.Services.AddMyAgentsRunScheduler(opts =>
        {
            opts.PollInterval = TimeSpan.FromSeconds(15);
        });

        using var host = builder.Build();
        await host.RunAsync();
    }

    private sealed class EchoRunHandler : IAgentRunHandler
    {
        public const string StableHandlerId = "postgres-echo";
        public string HandlerId => StableHandlerId;

        public ValueTask<AgentRunHandlerResult> ExecuteAsync(
            AgentRunContext context,
            CancellationToken cancellationToken = default)
        {
            Console.WriteLine($"[Worker] Executed run {context.RunId} (attempt {context.Attempt}): {context.InputJson}");
            return ValueTask.FromResult(AgentRunHandlerResult.Completed(context.InputJson));
        }
    }
}
