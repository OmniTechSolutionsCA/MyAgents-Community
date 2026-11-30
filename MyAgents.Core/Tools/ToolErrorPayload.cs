using System.Text.Json;

namespace MyAgents.Core.Tools;

/// <summary>
/// Builds the JSON payload returned to the model when a tool fails and
/// <see cref="ToolErrorMode.ReturnToModel"/> is enabled.
/// </summary>
public static class ToolErrorPayload
{
    /// <summary>
    /// Creates a JSON error payload describing a failed tool invocation.
    /// </summary>
    /// <param name="toolName">The name of the tool that failed.</param>
    /// <param name="exception">The exception thrown by the tool.</param>
    /// <param name="includeDetails">
    /// When <see langword="true"/>, the full exception (including stack trace) is included under
    /// <c>details</c>. Defaults to <see langword="false"/> so sensitive internals are not leaked
    /// to the model.
    /// </param>
    public static string Create(string toolName, Exception exception, bool includeDetails = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(exception);

        var payload = new Dictionary<string, object?>
        {
            ["error"] = true,
            ["tool"] = toolName,
            ["type"] = exception.GetType().Name,
            ["message"] = exception.Message,
        };

        if (includeDetails)
        {
            payload["details"] = exception.ToString();
        }

        return JsonSerializer.Serialize(payload);
    }
}
