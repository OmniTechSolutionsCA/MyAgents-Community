namespace MyAgents.Core.Tools;

/// <summary>
/// Produces a plain-text projection of tool result content parts. Used by observers,
/// trace sinks, and runtimes that can only carry text to the model.
/// </summary>
public static class ToolContentText
{
    /// <summary>
    /// Joins the text parts of <paramref name="parts"/>, or describes the non-text parts
    /// when the result contains no text at all.
    /// </summary>
    /// <param name="parts">The content parts produced by a tool.</param>
    /// <returns>A single-line or multi-line text projection of the result.</returns>
    public static string Summarize(IReadOnlyList<AgentContent> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);

        var text = string.Join("\n", parts.OfType<TextAgentContent>().Select(static part => part.Text));
        if (text.Length > 0)
            return text;

        return string.Join(", ", parts.Select(static part => part switch
        {
            ImageAgentContent image => $"image:{image.MediaType}",
            AudioAgentContent audio => $"audio:{audio.MediaType}",
            VideoAgentContent video => $"video:{video.MediaType}",
            DocumentAgentContent document => $"document:{document.MediaType}",
            DataAgentContent data => $"data:{data.MediaType}",
            UriImageAgentContent uriImage => $"image-uri:{uriImage.Uri}",
            _ => "content",
        }));
    }
}
