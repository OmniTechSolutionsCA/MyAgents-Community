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
            ["retryable"] = exception is ToolFailureException { Retryable: true },
        };

        if (includeDetails)
        {
            payload["details"] = exception.ToString();
        }

        return JsonSerializer.Serialize(payload);
    }

    /// <summary>
    /// Creates a JSON payload telling the model that it requested a tool that does not exist,
    /// listing the tools that are available so it can correct the call.
    /// </summary>
    /// <param name="toolName">The unknown tool name the model requested.</param>
    /// <param name="availableTools">The tool names that are registered for the turn.</param>
    public static string CreateNotFound(string toolName, IEnumerable<string> availableTools)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(availableTools);

        var payload = new Dictionary<string, object?>
        {
            ["error"] = true,
            ["tool"] = toolName,
            ["type"] = "UnknownTool",
            ["message"] = $"No tool named '{toolName}' is registered. Use one of the available tools.",
            ["retryable"] = true,
            ["availableTools"] = availableTools.ToArray(),
        };

        return JsonSerializer.Serialize(payload);
    }

    /// <summary>
    /// Creates a JSON payload telling the model that a tool loop limit was reached and that it
    /// must answer without further tool calls.
    /// </summary>
    /// <param name="toolName">The tool that exceeded the limit.</param>
    /// <param name="reason">A description of the limit that was exceeded.</param>
    public static string CreateLoopLimit(string toolName, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        var payload = new Dictionary<string, object?>
        {
            ["error"] = true,
            ["tool"] = toolName,
            ["type"] = "ToolLoopLimit",
            ["message"] = $"{reason} Answer without calling any more tools.",
            ["retryable"] = false,
        };

        return JsonSerializer.Serialize(payload);
    }
}
