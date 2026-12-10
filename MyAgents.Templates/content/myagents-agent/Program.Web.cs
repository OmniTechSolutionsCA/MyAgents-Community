#if (withSchedules)
using System.Text.Json;
#endif
using Microsoft.Extensions.AI;
using MyAgents.AspNetCore;
using MyAgents.Aspire;
using MyAgents.Core.Execution;

namespace MyAgentsApp;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        // 1. Model provider (IChatClient). DemoChatClient is deterministic so the app works with zero API keys;
        //    see DemoChatClient.cs for how to switch to Ollama, OpenAI, or any other Microsoft.Extensions.AI client.
        builder.Services.AddSingleton<IChatClient>(new DemoChatClient());
        builder.Services.AddSingleton<IAgentRunHandler, AgentTurnRunHandler>();

        // 2. PostgreSQL durable runs, hosted worker, scheduling, health checks, and OpenTelemetry from the
        //    Aspire-provided "agentsdb" connection string (ConnectionStrings:agentsdb).
        builder.AddMyAgentsAspire("agentsdb", options =>
        {
            options.EnableChatRuntime = true;
            options.EnsureSchemaOnStartup = true;
            options.EnableWorker = true;
#if (withSchedules)
            options.EnableScheduler = true;
#else
            options.EnableScheduler = false;
#endif
        });

        var app = builder.Build();

        // 3. Tenant-isolated control plane. Every request is bound to one tenant and can only reach that tenant's runs.
        //    In production, resolve the tenant from the authenticated user: add authentication and call
        //    .RequireAuthorization() on the returned group. The X-Tenant-Id header is honoured in Development only,
        //    because it trusts whatever the caller sends.
        var trustTenantHeader = app.Environment.IsDevelopment();
        app.MapMyAgentsControlPlane("/myagents", controlPlane =>
        {
            controlPlane.TenantResolver = httpContext =>
                httpContext.User.FindFirst("tenant_id")?.Value
                ?? (trustTenantHeader ? httpContext.Request.Headers["X-Tenant-Id"].FirstOrDefault() : null);
        });
        app.MapHealthChecks("/health");
#if (withSchedules)

        // 4. Start the host (this creates the PostgreSQL schema), then register a durable UTC cron schedule that
        //    submits an agent run for the "default" tenant at minute 0 of every hour.
        await app.StartAsync();
        await app.Services.GetRequiredService<IAgentScheduleStore>().UpsertAsync(new AgentScheduleDefinition(
            ScheduleId: "MyAgentsApp-hourly",
            CronExpression: "0 * * * *",
            HandlerId: AgentTurnRunHandler.Id,
            InputJson: JsonSerializer.Serialize(new { prompt = "What time is it in UTC?" }),
            ScopeKey: "default"));
        await app.WaitForShutdownAsync();
#else

        await app.RunAsync();
#endif
    }
}
