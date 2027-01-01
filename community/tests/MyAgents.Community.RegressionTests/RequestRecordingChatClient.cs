using Microsoft.Extensions.AI;

namespace MyAgents.Tests;

/// <summary>
/// Wraps another chat client and records what the runtime sent on each non-streaming model call:
/// the model ID and the names of the tools offered. Replies are delegated unchanged.
/// </summary>
internal sealed class RequestRecordingChatClient(IChatClient inner) : IChatClient
{
    /// <summary>The <see cref="ChatOptions.ModelId"/> of every call, in order (null when not set).</summary>
    public List<string?> ModelIds { get; } = [];

    /// <summary>The tool names offered on every call, in order.</summary>
    public List<IReadOnlyList<string>> ToolNamesPerCall { get; } = [];

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ModelIds.Add(options?.ModelId);
        ToolNamesPerCall.Add(options?.Tools?.OfType<AIFunction>().Select(f => f.Name).ToList() ?? []);
        return inner.GetResponseAsync(messages, options, cancellationToken);
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        inner.GetStreamingResponseAsync(messages, options, cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) => inner.GetService(serviceType, serviceKey);

    public void Dispose() => inner.Dispose();
}
