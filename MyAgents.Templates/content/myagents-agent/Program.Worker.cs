using System.Text.Json;
#if (usePostgres)
using System.Text.Json.Serialization.Metadata;
#endif
using Microsoft.Extensions.AI;
#if (usePostgres)
using Microsoft.Extensions.Configuration;
#endif
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Chat;
using MyAgents.Runtime.Workers;
#if (useSqlite)
using MyAgents.Runtime.Workers.Sqlite;
#endif
#if (usePostgres)
using MyAgents.Runtime.Workers.Postgres;
#endif

namespace MyAgentsApp;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);

        // 1. Model provider (IChatClient). DemoChatClient is deterministic so `dotnet run` works with zero API keys;
        //    see DemoChatClient.cs for how to switch to Ollama, OpenAI, or any other Microsoft.Extensions.AI client.
        builder.Services.AddSingleton<IChatClient>(new DemoChatClient());
        builder.Services.AddMyAgentsChatRuntime();

        // 2. Durable run backend.
#if (useSqlite)
        var databasePath = Path.GetFullPath("myagents.db");
        builder.Services.AddSingleton<IAgentRunBackend>(_ => new SqliteAgentRunBackend(databasePath));
#if (withSchedules)
        builder.Services.AddSingleton<IAgentScheduleStore>(_ => new SqliteAgentScheduleStore(databasePath));
#endif
#endif
#if (usePostgres)
        var connectionString = builder.Configuration.GetConnectionString("agentsdb");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "Set the 'agentsdb' PostgreSQL connection string (ConnectionStrings:agentsdb in appsettings.json or the ConnectionStrings__agentsdb environment variable).");
        }

        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var recordTypeInfo = (JsonTypeInfo<AgentRunRecord>)jsonOptions.GetTypeInfo(typeof(AgentRunRecord));
        builder.Services.AddSingleton(_ => new PostgresAgentRunBackend(connectionString, recordTypeInfo));
        builder.Services.AddSingleton<IAgentRunBackend>(sp => sp.GetRequiredService<PostgresAgentRunBackend>());
#if (withSchedules)
        builder.Services.AddSingleton(_ => new PostgresAgentScheduleStore(connectionString));
        builder.Services.AddSingleton<IAgentScheduleStore>(sp => sp.GetRequiredService<PostgresAgentScheduleStore>());
#endif
#endif

        // 3. Run handler and hosted worker.
        builder.Services.AddSingleton<IAgentRunHandler, AgentTurnRunHandler>();
        builder.Services.AddMyAgentsRunWorker();
#if (withSchedules)
        builder.Services.AddMyAgentsRunScheduler();
#endif

        using var host = builder.Build();
#if (usePostgres)
        await host.Services.GetRequiredService<PostgresAgentRunBackend>().EnsureSchemaAsync();
#if (withSchedules)
        await host.Services.GetRequiredService<PostgresAgentScheduleStore>().EnsureSchemaAsync();
#endif
#endif
#if (withSchedules)

        // 4. Durable UTC cron schedule: submits an agent run at minute 0 of every hour.
        await host.Services.GetRequiredService<IAgentScheduleStore>().UpsertAsync(new AgentScheduleDefinition(
            ScheduleId: "MyAgentsApp-hourly",
            CronExpression: "0 * * * *",
            HandlerId: AgentTurnRunHandler.Id,
            InputJson: JsonSerializer.Serialize(new { prompt = "What time is it in UTC?" })));
#endif

        await host.StartAsync();

        // Submit one demo run and wait for the worker to finish it.
        var backend = host.Services.GetRequiredService<IAgentRunBackend>();
        var submission = await backend.SubmitAsync(new AgentRunRequest(
            HandlerId: AgentTurnRunHandler.Id,
            InputJson: JsonSerializer.Serialize(new { prompt = "What time is it in UTC?" })));
        Console.WriteLine($"Submitted durable run {submission.RunId}.");

        for (var poll = 0; poll < 30; poll++)
        {
            var record = await backend.GetAsync(submission.RunId);
            if (record is { Status: AgentRunStatus.Succeeded or AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.DeadlineExceeded })
            {
                Console.WriteLine($"Run {record.RunId} finished as {record.Status}: {record.OutputJson}");
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        Console.WriteLine("The worker keeps processing durable runs. Press Ctrl+C to stop.");
        await host.WaitForShutdownAsync();
    }
}
