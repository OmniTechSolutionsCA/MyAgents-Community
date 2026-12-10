using System.Text.Json;
using MyAgents.Aspire;
using MyAgents.AspNetCore;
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

// Expose the tenant-isolated control-plane Minimal API (runs, depths, replay, cancel, resume) and health endpoint.
// Every request is bound to one tenant and can only reach that tenant's runs. In production, resolve the tenant from
// the authenticated user and call .RequireAuthorization() on the returned group. The X-Tenant-Id header is honoured in
// Development only, because it trusts whatever the caller sends.
var trustTenantHeader = app.Environment.IsDevelopment();
app.MapMyAgentsControlPlane("/myagents", controlPlane =>
{
    controlPlane.TenantResolver = httpContext =>
        httpContext.User.FindFirst("tenant_id")?.Value
        ?? (trustTenantHeader ? httpContext.Request.Headers["X-Tenant-Id"].FirstOrDefault() : null);
});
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

        // Serialize instead of interpolating: a tenant or run ID containing a quote must not corrupt the payload.
        var output = JsonSerializer.Serialize(new { tenant, runId = context.Lease.RunId });
        return ValueTask.FromResult(AgentRunHandlerResult.Completed(output));
    }
}
