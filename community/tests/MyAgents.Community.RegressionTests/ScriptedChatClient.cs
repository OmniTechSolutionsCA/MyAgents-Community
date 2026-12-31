using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using MyAgents.Core;

namespace MyAgents.Tests;

/// <summary>
/// A chat client whose replies come from a script, so runtime behaviour can be tested without a model.
/// Every prompt is recorded. If the script throws, the exception is the failed model call.
/// </summary>
internal sealed class ScriptedChatClient : IChatClient
{
    private readonly Func<IReadOnlyList<ChatMessage>, string> _reply;

    /// <summary>Replies from the last user message of each call.</summary>
    public ScriptedChatClient(Func<string, string> reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        _reply = messages => reply(messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty);
    }

    private ScriptedChatClient(Func<IReadOnlyList<ChatMessage>, string> reply)
    {
        _reply = reply;
    }

    /// <summary>Replies from the full message list of each call, including the system prompt.</summary>
    public static ScriptedChatClient FromMessages(Func<IReadOnlyList<ChatMessage>, string> reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        return new ScriptedChatClient(reply);
    }

    /// <summary>The last user message of every model call, in order.</summary>
    public List<string> UserPrompts { get; } = [];

    /// <summary>The number of messages sent in every model call, in order.</summary>
    public List<int> MessageCounts { get; } = [];

    public int Calls => UserPrompts.Count;

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var sent = messages.ToList();
        var prompt = sent.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
        UserPrompts.Add(prompt);
        MessageCounts.Add(sent.Count);
        var text = _reply(sent);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, response.Text);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>Attaches a middleware instance to an agent's pipeline.</summary>
internal sealed class MiddlewareFeature(IAgentMiddleware middleware) : IAgentFeature
{
    public void Contribute(AgentAssembly assembly) => assembly.Pipeline.Use(middleware);

    public ValueTask ContributeAsync(AgentAssembly assembly, CancellationToken cancellationToken)
    {
        Contribute(assembly);
        return ValueTask.CompletedTask;
    }
}
