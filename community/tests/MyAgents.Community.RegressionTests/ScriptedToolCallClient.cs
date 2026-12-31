using Microsoft.Extensions.AI;

namespace MyAgents.Tests;

/// <summary>
/// A chat client whose replies are built per call, so a test can make the model request a tool with native
/// function-call content (the form the runtime executes) and then answer once the tool result is in the conversation.
/// Every request is recorded. Streaming is not supported by this client.
/// </summary>
internal sealed class ScriptedToolCallClient(Func<IReadOnlyList<ChatMessage>, ChatResponse> respond) : IChatClient
{
    /// <summary>The full message list of every call, in order.</summary>
    public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

    public int Calls => Requests.Count;

    /// <summary>A plain assistant text reply.</summary>
    public static ChatResponse Text(string text) =>
        new(new ChatMessage(ChatRole.Assistant, text));

    /// <summary>An assistant text reply that reports fixed token usage.</summary>
    public static ChatResponse TextWithUsage(string text, int totalTokens) =>
        new(new ChatMessage(ChatRole.Assistant, text))
        {
            Usage = new UsageDetails
            {
                InputTokenCount = totalTokens,
                OutputTokenCount = 0,
                TotalTokenCount = totalTokens,
            },
        };

    /// <summary>An assistant reply that requests one tool call.</summary>
    public static ChatResponse ToolCall(string callId, string name, IDictionary<string, object?> arguments) =>
        new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, name, arguments)]));

    /// <summary>
    /// The text of every tool result in a message list. A result that is a list of content items (as MCP tools return)
    /// contributes the text of its text items.
    /// </summary>
    public static List<string> ToolResultTexts(IEnumerable<ChatMessage> messages) =>
        messages
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Select(r => r.Result switch
            {
                null => string.Empty,
                IEnumerable<AIContent> contents => string.Join(" ", contents.OfType<TextContent>().Select(t => t.Text)),
                var other => other.ToString() ?? string.Empty,
            })
            .ToList();

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var sent = messages.ToList();
        Requests.Add(sent);
        return Task.FromResult(respond(sent));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("ScriptedToolCallClient does not stream.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
