using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyAgents.Core;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;

namespace MyAgents.Tests;

/// <summary>
/// A tool whose behaviour is scripted per attempt. Every invocation is recorded with its arguments, so a test can count
/// attempts and see exactly what the runtime passed in.
/// </summary>
internal sealed class ScriptedTool(
    string name,
    Func<int, string, CancellationToken, Task<string>> behaviour,
    string? description = null) : ITool
{
    private int _calls;

    public string Name => name;

    public string? Description => description ?? $"Scripted tool {name}.";

    public string? ParametersSchemaJson => """{"type":"object","properties":{"name":{"type":"string"}}}""";

    /// <summary>The arguments of every invocation, in order.</summary>
    public List<string> Arguments { get; } = [];

    public int Calls => Volatile.Read(ref _calls);

    public async ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
    {
        lock (Arguments)
            Arguments.Add(jsonArguments);
        var attempt = Interlocked.Increment(ref _calls);
        return await behaviour(attempt, jsonArguments, cancellationToken);
    }

    /// <summary>A tool that always returns <paramref name="result"/>.</summary>
    public static ScriptedTool Returning(string name, string result) =>
        new(name, (_, _, _) => Task.FromResult(result));

    /// <summary>A tool that throws <paramref name="error"/> on every attempt.</summary>
    public static ScriptedTool Failing(string name, Func<Exception> error) =>
        new(name, (_, _, _) => Task.FromException<string>(error()));
}

/// <summary>
/// A scripted model that also records the tool mode of every request, so tool-choice tests can see what the runtime
/// asked the provider for.
/// </summary>
internal sealed class OptionsRecordingClient(Func<IReadOnlyList<ChatMessage>, ChatResponse> respond) : IChatClient
{
    public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

    /// <summary>The tool mode of every request, in order. Null when the request set none.</summary>
    public List<ChatToolMode?> ToolModes { get; } = [];

    /// <summary>The number of tools offered in every request, in order.</summary>
    public List<int> ToolCounts { get; } = [];

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var sent = messages.ToList();
        Requests.Add(sent);
        ToolModes.Add(options?.ToolMode);
        ToolCounts.Add(options?.Tools?.Count ?? 0);
        return Task.FromResult(respond(sent));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("OptionsRecordingClient does not stream.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>Session construction and scripted-model helpers for the tool policy tests.</summary>
internal static class ToolPolicyKit
{
    /// <summary>Creates a session over <paramref name="chat"/> with explicit runtime options.</summary>
    public static IAgentSession Session(
        IChatClient chat,
        ChatClientRuntimeOptions options,
        IReadOnlyList<IAgentFeature> features,
        IReadOnlyList<IAgentCapability>? capabilities = null,
        string sessionId = "tool-policy")
    {
        options.DefaultModelId ??= AgentTestKit.ModelId;
        var runtime = new ChatClientRuntime(chat, Options.Create(options));
        var factory = new DefaultAgentSessionFactory(runtime, new ServiceCollection().BuildServiceProvider());
        var definition = new AgentDefinition("tool-policy-agent", features, "Tool policy agent", capabilities ?? []);
        return factory.CreateSession(sessionId, definition);
    }

    /// <summary>
    /// A model that calls <paramref name="toolName"/> once per round until <paramref name="rounds"/> tool results are
    /// in the conversation, then answers with <paramref name="finalText"/>. <paramref name="arguments"/> picks the
    /// arguments of each call from the number of results already present.
    /// </summary>
    public static Func<IReadOnlyList<ChatMessage>, ChatResponse> CallThenAnswer(
        string toolName,
        int rounds,
        string finalText = "done",
        Func<int, IDictionary<string, object?>>? arguments = null) =>
        messages =>
        {
            var results = ScriptedToolCallClient.ToolResultTexts(messages).Count;
            return results < rounds
                ? ScriptedToolCallClient.ToolCall(
                    $"call-{results + 1}",
                    toolName,
                    arguments?.Invoke(results) ?? new Dictionary<string, object?> { ["name"] = "a" })
                : ScriptedToolCallClient.Text(finalText);
        };

    /// <summary>Returns the first exception of type <typeparamref name="T"/> in the inner-exception chain, or null.</summary>
    public static T? FindInChain<T>(Exception? exception)
        where T : Exception
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is T match)
                return match;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    var found = FindInChain<T>(inner);
                    if (found is not null)
                        return found;
                }
            }
        }

        return null;
    }
}
