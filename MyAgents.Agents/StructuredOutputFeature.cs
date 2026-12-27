using System.Text.Json;
using MyAgents.Core;

namespace MyAgents.Agents;

/// <summary>
/// Feature that enables strongly-typed structured output for an agent, configuring
/// the agent's schema and providing self-correction retries if the response is invalid JSON.
/// </summary>
/// <typeparam name="T">The target structured type.</typeparam>
public sealed class StructuredOutputFeature<T> : IAgentFeature
{
    private readonly int _maxValidationRetries;
    private readonly JsonSerializerOptions? _jsonSerializerOptions;
    private readonly string? _schemaName;
    private readonly string? _schemaDescription;
    private readonly bool? _strict;

    /// <summary>
    /// Creates a <see cref="StructuredOutputFeature{T}"/>.
    /// </summary>
    /// <param name="maxValidationRetries">Maximum self-correction retries when JSON validation fails.</param>
    /// <param name="jsonSerializerOptions">Optional JSON serializer options.</param>
    /// <param name="schemaName">Optional schema name.</param>
    /// <param name="schemaDescription">Optional schema description.</param>
    /// <param name="strict">Whether strict schema matching is enforced.</param>
    public StructuredOutputFeature(
        int maxValidationRetries = 2,
        JsonSerializerOptions? jsonSerializerOptions = null,
        string? schemaName = null,
        string? schemaDescription = null,
        bool? strict = true)
    {
        if (maxValidationRetries < 0)
            throw new ArgumentOutOfRangeException(nameof(maxValidationRetries), "Max validation retries cannot be negative.");

        _maxValidationRetries = maxValidationRetries;
        _jsonSerializerOptions = jsonSerializerOptions;
        _schemaName = schemaName;
        _schemaDescription = schemaDescription;
        _strict = strict;
    }

    /// <inheritdoc />
    public void Contribute(AgentAssembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        var format = AgentResponseFormat.ForType<T>(
            _schemaName,
            _schemaDescription,
            _jsonSerializerOptions,
            _strict);

        assembly.Pipeline.Use(new StructuredOutputMiddleware<T>(
            format,
            _maxValidationRetries,
            _jsonSerializerOptions));

        assembly.Capabilities.Add(AgentCapabilities.StructuredOutput);
    }
}

/// <summary>
/// Middleware that sets the <see cref="AgentResponseFormat"/> on each turn and validates/retries
/// if the model response does not conform to <typeparamref name="T"/>.
/// </summary>
public sealed class StructuredOutputMiddleware<T> : IAgentMiddleware
{
    private readonly AgentResponseFormat _format;
    private readonly int _maxValidationRetries;
    private readonly JsonSerializerOptions _jsonOptions;

    /// <summary>
    /// Creates a new <see cref="StructuredOutputMiddleware{T}"/>.
    /// </summary>
    public StructuredOutputMiddleware(
        AgentResponseFormat format,
        int maxValidationRetries = 2,
        JsonSerializerOptions? jsonSerializerOptions = null)
    {
        _format = format ?? throw new ArgumentNullException(nameof(format));
        if (maxValidationRetries < 0)
            throw new ArgumentOutOfRangeException(nameof(maxValidationRetries), "Max validation retries cannot be negative.");

        _maxValidationRetries = maxValidationRetries;
        _jsonOptions = jsonSerializerOptions ?? JsonSerializerOptions.Default;
    }

    /// <inheritdoc />
    public async ValueTask<AgentTurnResult> InvokeAsync(
        AgentTurnContext context,
        Func<AgentTurnContext, CancellationToken, ValueTask<AgentTurnResult>> next,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        context.Capabilities.Set(_format);

        var currentContext = context;
        var accumulator = new TelemetryAccumulator();
        var failures = new List<StructuredOutputFailureKind>();
        var attempts = 0;

        for (var attempt = 0; attempt <= _maxValidationRetries; attempt++)
        {
            attempts++;
            context.Capabilities.Set(StructuredOutputProviderSignal.Empty);

            AgentTurnResult result;
            try
            {
                result = await next(currentContext, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (StructuredOutputFailureNormalizer.TryFromException(ex, out var providerFailure))
            {
                failures.Add(providerFailure.Kind);
                if (attempt == _maxValidationRetries)
                {
                    RecordSummary(context, attempts, failures, accumulator);
                    throw CreateFailureException(providerFailure, attempts, string.Empty, accumulator, failures, ex);
                }

                currentContext = AppendCorrection(currentContext, providerFailure, failedOutput: null);
                continue;
            }

            accumulator.Add(result.Telemetry);
            var signal = context.Capabilities.TryGet<StructuredOutputProviderSignal>(out var providerSignal)
                ? providerSignal
                : null;
            var assistantMessage = result.Output.LastOrDefault(static m =>
                string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase));
            var rawContent = assistantMessage?.Content?.Trim() ?? string.Empty;

            var failure = StructuredOutputFailureNormalizer.FromProviderSignal(signal);
            if (failure is null && (assistantMessage is null || string.IsNullOrWhiteSpace(rawContent)))
            {
                failure = StructuredOutputFailureNormalizer.IsToolCallFinish(signal)
                    ? new StructuredOutputFailure(
                        StructuredOutputFailureKind.SchemaEnforcementFailed,
                        "The provider omitted the strict structured-output payload (finish_reason/stop_reason=tool_calls).",
                        DiscardFromHistory: true)
                    : StructuredOutputFailureNormalizer.EmptyOutput();
            }

            var content = rawContent;
            if (failure is null)
            {
                content = StripCodeFences(rawContent);
                try
                {
                    var parsed = JsonSerializer.Deserialize<T>(content, _jsonOptions);
                    if (parsed is not null)
                    {
                        RecordSummary(context, attempts, failures, accumulator);
                        return result with { Telemetry = accumulator.Build() };
                    }

                    failure = StructuredOutputFailureNormalizer.JsonMismatch(
                        "The JSON response deserialized to null.",
                        looksTruncated: false);
                }
                catch (JsonException ex)
                {
                    failure = StructuredOutputFailureNormalizer.JsonMismatch(
                        ex.Message,
                        StructuredOutputFailureNormalizer.LooksLikeTruncatedJson(content));
                }
            }

            failures.Add(failure.Kind);
            if (attempt == _maxValidationRetries)
            {
                RecordSummary(context, attempts, failures, accumulator);
                throw CreateFailureException(failure, attempts, content, accumulator, failures, innerException: null);
            }

            currentContext = AppendCorrection(
                currentContext,
                failure,
                failure.DiscardFromHistory ? null : result.Output);
        }

        // The loop always returns or throws on its final attempt.
        throw new InvalidOperationException(
            $"The model failed to produce valid JSON for '{typeof(T).Name}'.");
    }

    private static string StripCodeFences(string content)
    {
        if (content.StartsWith("```json", StringComparison.OrdinalIgnoreCase))
        {
            content = content["```json".Length..];
            if (content.EndsWith("```", StringComparison.Ordinal))
                content = content[..^3];
            return content.Trim();
        }

        if (content.StartsWith("```", StringComparison.Ordinal))
        {
            content = content[3..];
            if (content.EndsWith("```", StringComparison.Ordinal))
                content = content[..^3];
            return content.Trim();
        }

        return content;
    }

    private static AgentTurnContext AppendCorrection(
        AgentTurnContext context,
        StructuredOutputFailure failure,
        IReadOnlyList<AgentMessage>? failedOutput)
    {
        IEnumerable<AgentMessage> messages = context.Messages;
        if (failedOutput is { Count: > 0 })
            messages = messages.Concat(failedOutput);

        var correction = failure.Kind switch
        {
            StructuredOutputFailureKind.SchemaEnforcementFailed =>
                "The provider failed to enforce the structured output schema (schema_enforcement_failed). The failed response was discarded. Please return a complete JSON response that matches the required schema.",
            StructuredOutputFailureKind.Truncated =>
                "The response was truncated before the structured JSON was complete (truncated). Please return a shorter, complete JSON response that matches the required schema.",
            StructuredOutputFailureKind.Refusal =>
                "The model refused to produce the structured output (refusal). Please provide the required structured JSON response.",
            StructuredOutputFailureKind.ProviderRejected =>
                $"The provider rejected the structured-output request (provider_rejected): {failure.Detail} Please retry with a valid structured JSON response.",
            StructuredOutputFailureKind.ProviderStreamError =>
                $"The provider stream failed (provider_stream_error): {failure.Detail} Please retry with a valid structured JSON response.",
            StructuredOutputFailureKind.EmptyOutput =>
                "The response was empty (empty_output). Please provide the required structured JSON response.",
            _ => $"{failure.Detail} Please correct the JSON to match the expected schema.",
        };

        messages = messages.Append(new AgentMessage("user", correction));
        return context with { Messages = messages.ToArray() };
    }

    private static void RecordSummary(
        AgentTurnContext context,
        int attempts,
        List<StructuredOutputFailureKind> failures,
        TelemetryAccumulator accumulator)
    {
        context.Capabilities.Set(new StructuredOutputExecutionSummary(
            attempts,
            failures.ToArray(),
            accumulator.PromptTokens,
            accumulator.CompletionTokens));
    }

    private static InvalidOperationException CreateFailureException(
        StructuredOutputFailure failure,
        int attempts,
        string lastContent,
        TelemetryAccumulator accumulator,
        List<StructuredOutputFailureKind> failures,
        Exception? innerException)
    {
        var message =
            $"The model failed to produce valid JSON for '{typeof(T).Name}' after {attempts} attempt(s) " +
            $"(failure={failure.WireName}, attempts={attempts}, promptTokens={FormatTokens(accumulator.PromptTokens)}, " +
            $"completionTokens={FormatTokens(accumulator.CompletionTokens)}). {failure.Detail}";
        if (!string.IsNullOrWhiteSpace(lastContent))
            message += $" Last output: {lastContent}";

        var exception = innerException is null
            ? new InvalidOperationException(message)
            : new InvalidOperationException(message, innerException);
        exception.Data["StructuredOutputFailureKind"] = failure.WireName;
        exception.Data["Attempts"] = attempts;
        exception.Data["Failures"] = string.Join(",", failures.Select(static kind => kind.ToString()));
        if (accumulator.PromptTokens is { } promptTokens)
            exception.Data["PromptTokens"] = promptTokens;
        if (accumulator.CompletionTokens is { } completionTokens)
            exception.Data["CompletionTokens"] = completionTokens;
        if (accumulator.Build().TotalTokens is { } totalTokens)
            exception.Data["TotalTokens"] = totalTokens;
        return exception;
    }

    private static string FormatTokens(int? tokens)
        => tokens.HasValue ? tokens.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "n/a";

    private sealed class TelemetryAccumulator
    {
        private TimeSpan _duration;
        private int _toolCalls;
        private int? _promptTokens;
        private int? _completionTokens;
        private string? _modelId;
        private int _toolOutputCharsElided;

        public int? PromptTokens => _promptTokens;

        public int? CompletionTokens => _completionTokens;

        public void Add(AgentTurnTelemetry telemetry)
        {
            _duration += telemetry.TurnDuration;
            _toolCalls += telemetry.ToolCalls;
            _promptTokens = AddTokens(_promptTokens, telemetry.PromptTokens);
            _completionTokens = AddTokens(_completionTokens, telemetry.CompletionTokens);
            _modelId = telemetry.ModelId ?? _modelId;
            _toolOutputCharsElided += telemetry.ToolOutputCharsElided;
        }

        public AgentTurnTelemetry Build()
            => new(_duration, _toolCalls, _promptTokens, _completionTokens, _modelId)
            {
                ToolOutputCharsElided = _toolOutputCharsElided,
            };

        private static int? AddTokens(int? total, int? value)
        {
            if (!value.HasValue)
                return total;

            var sum = (long)(total ?? 0) + value.Value;
            return (int)Math.Min(int.MaxValue, sum);
        }
    }
}
