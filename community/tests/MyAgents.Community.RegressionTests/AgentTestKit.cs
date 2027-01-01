using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;
using OllamaSharp;

namespace MyAgents.Tests;

/// <summary>Shared setup for tests that drive MyAgents against the local Ollama model.</summary>
internal static class AgentTestKit
{
    public const string OllamaEndpoint = "http://localhost:11434";
    public const string ModelId = "lfm3:1.7b";

    public static IChatClient CreateChatClient() =>
        new OllamaApiClient(new Uri(OllamaEndpoint), ModelId);

    public static IAgentSession CreateSession(
        IChatClient chat,
        string sessionId,
        IReadOnlyList<IAgentFeature> features,
        IServiceProvider? rootServices = null,
        int? maxToolRoundTrips = null)
    {
        var runtimeOptions = new ChatClientRuntimeOptions
        {
            DefaultModelId = ModelId,
            Temperature = 0.1f,
        };
        if (maxToolRoundTrips is not null)
            runtimeOptions.MaxToolRoundTrips = maxToolRoundTrips.Value;
        var options = Options.Create(runtimeOptions);
        var runtime = new ChatClientRuntime(chat, options);
        var factory = new DefaultAgentSessionFactory(
            runtime,
            rootServices ?? new ServiceCollection().BuildServiceProvider());
        var definition = new AgentDefinition("capability-test", features, "Capability test agent", []);
        return factory.CreateSession(sessionId, definition);
    }

    public static List<AgentMessage> UserMessage(string text) =>
        [new AgentMessage("user", text, null, null, null, null)];

    public static IAgentSessionFactory CreateSessionFactory(IChatClient chat, IServiceProvider rootServices)
    {
        var options = Options.Create(new ChatClientRuntimeOptions
        {
            DefaultModelId = ModelId,
            Temperature = 0.1f,
        });
        var runtime = new ChatClientRuntime(chat, options);
        return new DefaultAgentSessionFactory(runtime, rootServices);
    }

    /// <summary>Source-free JSON type info for a type, as the Workers handler requires.</summary>
    public static JsonTypeInfo<T> JsonInfo<T>() =>
        (JsonTypeInfo<T>)JsonSerializerOptions.Default.GetTypeInfo(typeof(T))!;

    public static string AssistantText(AgentTurnResult result) =>
        string.Join(
            " ",
            result.Output.Where(m => m.Role == "assistant").Select(m => m.Content));
}

/// <summary>Registers a service with the agent's session services, so the runtime can resolve it.</summary>
internal sealed class ServiceFeature<T>(T service) : IAgentFeature
    where T : class
{
    public void Contribute(AgentAssembly assembly) => assembly.RegisterSessionService<T>(service);

    public ValueTask ContributeAsync(AgentAssembly assembly, CancellationToken cancellationToken)
    {
        Contribute(assembly);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Adds a system prompt to the agent's prompt builder.</summary>
internal sealed class SystemPromptFeature(string systemPrompt) : IAgentFeature
{
    public void Contribute(AgentAssembly assembly) => assembly.Prompts.AddSystem(systemPrompt);

    public ValueTask ContributeAsync(AgentAssembly assembly, CancellationToken cancellationToken)
    {
        Contribute(assembly);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Records every tool call the runtime makes.</summary>
internal sealed class RecordingToolObserver : IToolCallObserver
{
    public List<string> CalledTools { get; } = [];

    public ValueTask OnToolCallingAsync(ToolCallObservation call, CancellationToken cancellationToken)
    {
        CalledTools.Add(call.ToolName);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnToolCalledAsync(ToolResultObservation result, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;
}
