using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Runtime.Chat;

namespace MyAgentsApp;

internal static class Program
{
    public static async Task Main()
    {
        var services = new ServiceCollection();

        // 1. Model provider (IChatClient)
        // Out of the box this uses a deterministic local demo client so `dotnet run` works with zero API keys.
        // To switch to a real provider, replace DemoChatClient with any Microsoft.Extensions.AI IChatClient:
        //   - Ollama:  new OllamaApiClient(new Uri("http://localhost:11434"), "llama3.2")
        //   - OpenAI:  new OpenAIClient(Environment.GetEnvironmentVariable("OPENAI_API_KEY")!).GetChatClient("gpt-4o-mini").AsIChatClient()
        services.AddSingleton<IChatClient>(new DemoChatClient());
        services.AddMyAgentsChatRuntime();
//#if (backend == "sqlite")
        // Durable SQLite run backend:
        // services.AddSingleton<MyAgents.Core.Execution.IAgentRunBackend>(new MyAgents.Runtime.Workers.Sqlite.SqliteAgentRunBackend("myagents.db"));
        // services.AddMyAgentsRunWorker();
//#endif
//#if (backend == "postgres")
        // Durable PostgreSQL run backend:
        // services.AddSingleton<MyAgents.Core.Execution.IAgentRunBackend>(/* new PostgresAgentRunBackend(connString, recordTypeInfo) */);
        // services.AddMyAgentsRunWorker();
//#endif
//#if (aspire)
        // .NET Aspire single-call wiring (in a HostApplicationBuilder / WebApplicationBuilder):
        // builder.AddMyAgentsAspire("agentsdb", opts => opts.EnsureSchemaOnStartup = true);
        // app.MapMyAgentsControlPlane("/myagents");
//#endif
//#if (withSchedules)
        // Durable UTC cron scheduling:
        // services.AddMyAgentsRunScheduler();
//#endif

        await using var provider = services.BuildServiceProvider();
        var sessionFactory = provider.GetRequiredService<IAgentSessionFactory>();

        // 2. Compose your agent definition with tools (see AgentTools.cs to add your own [AgentTool] methods)
        var tools = new ToolsFeature()
            .AddFunction(AgentTools.GetUtcTime,
                name: "get_utc_time",
                description: "Returns the current UTC timestamp in ISO-8601 format.");

        var definition = new AgentDefinition("MyAgentsApp", [tools]);

        // 3. Create a session and run a turn
        await using var session = sessionFactory.CreateSession("demo-session-1", definition);
        var result = await session.InvokeAsync([AgentMessage.FromText("user", "What time is it in UTC?")]);

        foreach (var message in result.Output)
        {
            Console.WriteLine(message.Content);
        }
    }

    private sealed class DemoChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var toolResult = messages
                .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
                .LastOrDefault();

            if (toolResult is null)
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    [new FunctionCallContent("demo-call-1", "get_utc_time", new Dictionary<string, object?>())])));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                $"The current UTC time is {toolResult.Result}. (Powered by MyAgents Community demo client)")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
