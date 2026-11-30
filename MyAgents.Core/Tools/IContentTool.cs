namespace MyAgents.Core.Tools;

/// <summary>
/// Optional extension of <see cref="ITool"/> for tools that produce multi-modal results
/// (images, audio, documents, resource links) instead of a single text payload.
/// </summary>
/// <remarks>
/// Runtimes that can carry rich content to the model (for example the native
/// <c>IChatClient</c> runtime) call <see cref="InvokeContentAsync"/> and forward every
/// returned part. Runtimes that can only carry text — such as the text-envelope
/// <c>FunctionCallingMiddleware</c> — fall back to <see cref="ITool.InvokeAsync"/>, so an
/// implementation must keep both members consistent.
/// </remarks>
public interface IContentTool : ITool
{
    /// <summary>
    /// Invokes the tool with JSON arguments and returns the result as content parts.
    /// </summary>
    /// <param name="jsonArguments">Tool arguments as a JSON string.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The ordered content parts produced by the tool.</returns>
    ValueTask<IReadOnlyList<AgentContent>> InvokeContentAsync(
        string jsonArguments,
        CancellationToken cancellationToken = default);
}
