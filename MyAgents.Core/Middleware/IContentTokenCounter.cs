namespace MyAgents.Core;

/// <summary>
/// Counts the tokens a single <see cref="AgentContent"/> part contributes to a message.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ITokenCounter"/> measures text, but a message whose payload lives in
/// <see cref="AgentMessage.ContentParts"/> carries little or no <see cref="AgentMessage.Content"/>: the base record
/// documents that field as "a text summary or empty" once parts are present. A trimmer that counts only that field
/// therefore treats an image or a document as free.
/// </para>
/// <para>
/// Implement this alongside <see cref="ITokenCounter"/> when the counter can estimate binary parts. Trimmers use it
/// when available and fall back to counting text only otherwise, so an existing counter keeps working unchanged.
/// </para>
/// </remarks>
public interface IContentTokenCounter
{
    /// <summary>
    /// Returns the token cost attributable to a content part.
    /// </summary>
    /// <param name="content">The part to measure; never <see langword="null"/>.</param>
    /// <returns>A positive token count, including for an empty binary part.</returns>
    int CountContent(AgentContent content);
}
