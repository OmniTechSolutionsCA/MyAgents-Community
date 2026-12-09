using Microsoft.Extensions.AI;

namespace MyAgentsApp;

/// <summary>
/// Deterministic local chat client so <c>dotnet run</c> works with zero API keys. It calls the
/// <c>get_utc_time</c> tool once, then answers with the tool result.
/// </summary>
/// <remarks>
/// Replace it with any <c>Microsoft.Extensions.AI</c> <see cref="IChatClient"/>, for example:
/// <list type="bullet">
/// <item>Ollama: <c>new OllamaApiClient(new Uri("http://localhost:11434"), "llama3.2")</c></item>
/// <item>OpenAI: <c>new OpenAIClient(Environment.GetEnvironmentVariable("OPENAI_API_KEY")!).GetChatClient("gpt-4o-mini").AsIChatClient()</c></item>
/// </list>
/// </remarks>
internal sealed class DemoChatClient : IChatClient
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

    public void Dispose()
    {
    }
}
