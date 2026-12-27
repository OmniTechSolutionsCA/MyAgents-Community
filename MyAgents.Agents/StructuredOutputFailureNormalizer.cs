using MyAgents.Core;

namespace MyAgents.Agents;

/// <summary>
/// Converts provider signals, exceptions, and response text into explicit structured-output failures.
/// </summary>
internal static class StructuredOutputFailureNormalizer
{
    public static StructuredOutputFailure? FromProviderSignal(StructuredOutputProviderSignal? signal)
    {
        if (signal is null)
            return null;

        var parts = new List<string>(4);
        AddPart(parts, "finish_reason", signal.FinishReason);
        AddPart(parts, "stop_reason", signal.StopReason);
        AddPart(parts, "error_code", signal.ErrorCode);
        AddPart(parts, "error", signal.ErrorMessage);
        if (parts.Count == 0)
            return null;

        var descriptor = string.Join("; ", parts);
        if (ContainsSchemaEnforcement(descriptor))
        {
            return new StructuredOutputFailure(
                StructuredOutputFailureKind.SchemaEnforcementFailed,
                $"The provider reported a schema enforcement failure ({descriptor}).",
                DiscardFromHistory: true);
        }

        if (ContainsTruncation(descriptor))
        {
            return new StructuredOutputFailure(
                StructuredOutputFailureKind.Truncated,
                $"The provider response was truncated ({descriptor}).",
                DiscardFromHistory: true);
        }

        if (ContainsRefusal(descriptor))
        {
            return new StructuredOutputFailure(
                StructuredOutputFailureKind.Refusal,
                $"The provider refused to produce the structured response ({descriptor}).",
                DiscardFromHistory: true);
        }

        if (!string.IsNullOrWhiteSpace(signal.ErrorCode) || !string.IsNullOrWhiteSpace(signal.ErrorMessage))
        {
            var kind = descriptor.Contains("stream", StringComparison.OrdinalIgnoreCase)
                ? StructuredOutputFailureKind.ProviderStreamError
                : StructuredOutputFailureKind.ProviderRejected;
            return new StructuredOutputFailure(
                kind,
                $"The provider reported an error ({descriptor}).",
                DiscardFromHistory: true);
        }

        return null;
    }

    public static bool IsToolCallFinish(StructuredOutputProviderSignal? signal)
    {
        if (signal is null)
            return false;

        return IsToolCallReason(signal.FinishReason) || IsToolCallReason(signal.StopReason);
    }

    public static bool TryFromException(Exception exception, out StructuredOutputFailure failure)
    {
        failure = null!;
        if (exception is OperationCanceledException)
            return false;

        var message = exception.Message ?? string.Empty;
        if (message.Contains("returned no response message", StringComparison.OrdinalIgnoreCase))
        {
            failure = EmptyOutput();
            return true;
        }

        if (ContainsSchemaEnforcement(message))
        {
            failure = new StructuredOutputFailure(
                StructuredOutputFailureKind.SchemaEnforcementFailed,
                $"The provider reported a schema enforcement failure: {message}",
                DiscardFromHistory: true);
            return true;
        }

        if (ContainsTruncation(message))
        {
            failure = new StructuredOutputFailure(
                StructuredOutputFailureKind.Truncated,
                $"The provider response was truncated: {message}",
                DiscardFromHistory: true);
            return true;
        }

        if (ContainsRefusal(message))
        {
            failure = new StructuredOutputFailure(
                StructuredOutputFailureKind.Refusal,
                $"The provider refused to produce the structured response: {message}",
                DiscardFromHistory: true);
            return true;
        }

        if (exception is HttpRequestException httpException)
        {
            var status = httpException.StatusCode is { } code
                ? $"HTTP {(int)code} {code}"
                : "HTTP error";
            failure = new StructuredOutputFailure(
                StructuredOutputFailureKind.ProviderRejected,
                $"The provider rejected the structured-output request ({status}; {exception.GetType().Name}): {message}",
                DiscardFromHistory: true);
            return true;
        }

        if (exception is IOException or TimeoutException or System.Net.Sockets.SocketException)
        {
            failure = new StructuredOutputFailure(
                StructuredOutputFailureKind.ProviderStreamError,
                $"The provider stream failed ({exception.GetType().Name}): {message}",
                DiscardFromHistory: true);
            return true;
        }

        if (message.Contains("stream", StringComparison.OrdinalIgnoreCase) &&
            (message.Contains("error", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("fail", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("closed", StringComparison.OrdinalIgnoreCase)))
        {
            failure = new StructuredOutputFailure(
                StructuredOutputFailureKind.ProviderStreamError,
                $"The provider stream failed: {message}",
                DiscardFromHistory: true);
            return true;
        }

        if (message.Contains("bedrock", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("finish_reason", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("stop_reason", StringComparison.OrdinalIgnoreCase))
        {
            failure = new StructuredOutputFailure(
                StructuredOutputFailureKind.ProviderRejected,
                $"The provider reported a structured-output rejection: {message}",
                DiscardFromHistory: true);
            return true;
        }

        return false;
    }

    public static StructuredOutputFailure EmptyOutput()
        => new(
            StructuredOutputFailureKind.EmptyOutput,
            "The response was empty.",
            DiscardFromHistory: true);

    public static StructuredOutputFailure JsonMismatch(string detail, bool looksTruncated)
        => looksTruncated
            ? new StructuredOutputFailure(
                StructuredOutputFailureKind.Truncated,
                $"The JSON response was truncated before it was complete: {detail}",
                DiscardFromHistory: true)
            : new StructuredOutputFailure(
                StructuredOutputFailureKind.JsonMismatch,
                $"The JSON output was invalid: {detail}",
                DiscardFromHistory: false);

    public static bool LooksLikeTruncatedJson(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return false;

        var trimmed = content.Trim();
        if (trimmed[0] is not ('{' or '['))
            return false;

        var depth = 0;
        var inString = false;
        var escaped = false;
        foreach (var character in trimmed)
        {
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '"')
                {
                    inString = false;
                }
                continue;
            }

            switch (character)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                case '[':
                    depth++;
                    break;
                case '}':
                case ']':
                    depth--;
                    break;
            }
        }

        return inString || escaped || depth > 0;
    }

    private static void AddPart(List<string> parts, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            parts.Add($"{label}={value}");
    }

    private static bool IsToolCallReason(string? reason)
        => !string.IsNullOrWhiteSpace(reason) &&
           (reason.Contains("tool_calls", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("tool_call", StringComparison.OrdinalIgnoreCase));

    private static bool ContainsSchemaEnforcement(string text)
        => text.Contains("schema_enforcement_failed", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("schema_enforcement_error", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("schemaenforcementfailed", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("schema enforcement fail", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("strict tool call was omitted", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("omitted invalid strict tool", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsTruncation(string text)
        => text.Contains("max_tokens", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("max_output_tokens", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("max_token", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("=length", StringComparison.OrdinalIgnoreCase) ||
           text.Contains(":length", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("\"length\"", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("finish_reason: length", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("finish_reason: \"length\"", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("truncated", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("cut off", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsRefusal(string text)
        => text.Contains("refusal", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("content_filter", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("contentfilter", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("content filter", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("guardrail", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("safety filter", StringComparison.OrdinalIgnoreCase);
}
