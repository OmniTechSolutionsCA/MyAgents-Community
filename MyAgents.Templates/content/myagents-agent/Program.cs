using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Core;
using MyAgents.Runtime.Chat;

namespace MyAgentsApp;

internal static class Program
{
    public static async Task Main()
    {
        var services = new ServiceCollection();

        // 1. Model provider (IChatClient). DemoChatClient is deterministic so `dotnet run` works with zero API keys;
        //    see DemoChatClient.cs for how to switch to Ollama, OpenAI, or any other Microsoft.Extensions.AI client.
        services.AddSingleton<IChatClient>(new DemoChatClient());
        services.AddMyAgentsChatRuntime();

        await using var provider = services.BuildServiceProvider();
        var sessionFactory = provider.GetRequiredService<IAgentSessionFactory>();

        // 2. Compose your agent definition with tools (see AgentDefinitionFactory.cs and AgentTools.cs).
        var definition = AgentDefinitionFactory.Create();

        // 3. Create a session and run a turn.
        await using var session = sessionFactory.CreateSession("demo-session-1", definition);
        var result = await session.InvokeAsync([AgentMessage.FromText("user", "What time is it in UTC?")]);

        foreach (var message in result.Output)
        {
            Console.WriteLine(message.Content);
        }
    }
}
