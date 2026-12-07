using MyAgents.Aspire;
using MyAgents.Core.Execution;
using MyAgents.Core.Security;

var builder = WebApplication.CreateBuilder(args);

// Register a sample durable agent run handler that reads the active ambient tenant context.
builder.Services.AddSingleton<IAgentRunHandler, EchoTenantRunHandler>();

// Wire Postgres durable runs, UTC scheduling, worker, health checks, and OTel in one call.
builder.AddMyAgentsAspire("agentsdb", options =>
{
    options.EnsureSchemaOnStartup = true;
    options.EnableHealthChecks = true;
    options.EnableTelemetry = true;
    options.EnableWorker = true;
    options.EnableScheduler = true;
});

var app = builder.Build();

// Expose the full control-plane Minimal API (runs, depths, replay, cancel, resume) and health endpoint.
app.MapMyAgentsControlPlane("/myagents");
app.MapHealthChecks("/health");

app.Run();

internal sealed class EchoTenantRunHandler(IAgentTenantContextAccessor tenantAccessor) : IAgentRunHandler
{
    public string HandlerId => "echo";

    public ValueTask<AgentRunHandlerResult> ExecuteAsync(
        AgentRunContext context,
        CancellationToken cancellationToken = default)
    {
        var tenant = tenantAccessor.Current?.TenantId ?? "default";
        var output = $"{{\"tenant\":\"{tenant}\",\"runId\":\"{context.Lease.RunId}\"}}";
        return ValueTask.FromResult(AgentRunHandlerResult.Completed(output));
    }
}
