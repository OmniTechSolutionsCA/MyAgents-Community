using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using MyAgents.Core.Environments;
using MyAgents.Core.Tools;

namespace MyAgents.Core;

/// <summary>
/// Runtime-agnostic tool execution middleware.
///
/// When the inner agent returns an assistant message containing a supported
/// function-call envelope, the middleware resolves the requested tool from the
/// session <see cref="ToolCatalog"/>, invokes it, appends a tool message to the
/// conversation, and reinvokes the inner pipeline until the agent returns a
/// normal assistant response.
/// </summary>
/// <remarks>
/// Supported envelopes:
/// <code>
/// { "type": "function_call", "name": "weather", "arguments": { "city": "London" } }
/// { "tool": "weather", "arguments": "{\"city\":\"London\"}" }
/// { "function": { "name": "weather", "arguments": { "city": "London" } }, "id": "call-1" }
/// </code>
/// </remarks>
public sealed class FunctionCallingMiddleware : IAgentMiddleware
{
    private readonly int _maxToolRoundTrips;
    private readonly ToolErrorMode _toolErrorMode;
    private readonly bool _includeToolErrorDetails;
    private readonly bool _terminateOnUnknownTool;
    private readonly int _maxConsecutiveToolErrors;
    private readonly ToolRetryPolicy? _defaultToolRetryPolicy;
    private readonly ToolLoopPolicy? _toolLoopPolicy;

    public FunctionCallingMiddleware(
        int maxToolRoundTrips = 8,
        ToolErrorMode toolErrorMode = ToolErrorMode.Throw,
        bool includeToolErrorDetails = false,
        bool terminateOnUnknownTool = false,
        int maxConsecutiveToolErrors = 3,
        ToolRetryPolicy? defaultToolRetryPolicy = null,
        ToolLoopPolicy? toolLoopPolicy = null)
    {
        if (maxToolRoundTrips < 1)
            throw new ArgumentOutOfRangeException(nameof(maxToolRoundTrips), "At least one tool round-trip must be allowed.");
        if (maxConsecutiveToolErrors < 0)
            throw new ArgumentOutOfRangeException(nameof(maxConsecutiveToolErrors), "The consecutive tool error budget must not be negative.");
        defaultToolRetryPolicy?.Validate();
        toolLoopPolicy?.Validate();

        _maxToolRoundTrips = maxToolRoundTrips;
        _toolErrorMode = toolErrorMode;
        _includeToolErrorDetails = includeToolErrorDetails;
        _terminateOnUnknownTool = terminateOnUnknownTool;
        _maxConsecutiveToolErrors = maxConsecutiveToolErrors;
        _defaultToolRetryPolicy = defaultToolRetryPolicy;
        _toolLoopPolicy = toolLoopPolicy;
    }

    public async ValueTask<AgentTurnResult> InvokeAsync(
        AgentTurnContext context,
        Func<AgentTurnContext, CancellationToken, ValueTask<AgentTurnResult>> next,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var toolCatalog = context.Services.GetService<ToolCatalog>();
        if (toolCatalog is null)
            return await next(context, cancellationToken).ConfigureAwait(false);

        var dynamicToolSource = context.Services.GetService<IDynamicToolSource>();
        var observers = context.Services.GetService<IReadOnlyList<IToolCallObserver>>()
            ?? Array.Empty<IToolCallObserver>();
        var approvalPolicy = context.Services.GetService<IToolApprovalPolicy>();
        var approvalStore = context.Services.GetService<IToolApprovalStore>();
        var traceSink = context.Services.GetService<IRunTraceSink>();
        var policyRegistry = context.Services.GetService<ToolPolicyRegistry>();

        var currentContext = context;
        var accumulatedToolCalls = 0;
        var failureCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var loopGuard = _toolLoopPolicy is null ? null : new ToolLoopGuard(_toolLoopPolicy);

        // A per-turn "no tools" choice short-circuits the loop: the model must not call tools,
        // so any envelope it emits is treated as ordinary assistant text.
        if (context.Capabilities.TryGet<AgentToolChoice>(out var toolChoice) &&
            toolChoice is AgentToolChoice.NoneChoice)
        {
            return await next(context, cancellationToken).ConfigureAwait(false);
        }

        for (var roundTrip = 0; roundTrip <= _maxToolRoundTrips; roundTrip++)
        {
            var result = await next(currentContext, cancellationToken).ConfigureAwait(false);
            var assistantMessage = result.Output.LastOrDefault(static m =>
                string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase));

            if (assistantMessage is null ||
                !AgentFunctionCallSerializer.TryParse(assistantMessage.Content, out var functionCall))
            {
                return accumulatedToolCalls == 0
                    ? result
                    : result with
                    {
                        Telemetry = result.Telemetry with
                        {
                            ToolCalls = result.Telemetry.ToolCalls + accumulatedToolCalls,
                        },
                    };
            }

            if (roundTrip == _maxToolRoundTrips)
            {
                throw new InvalidOperationException(
                    $"Function-calling exceeded the configured limit of {_maxToolRoundTrips} tool round-trip(s).");
            }

            var loopReason = loopGuard?.Record(functionCall.Name, functionCall.ArgumentsJson);
            if (loopReason is not null && _toolLoopPolicy is not null)
            {
                if (_toolLoopPolicy.ExitBehavior == ToolLoopExitBehavior.Error)
                    throw new ToolLoopLimitExceededException(functionCall.Name, loopReason);

                if (_toolLoopPolicy.ExitBehavior == ToolLoopExitBehavior.End)
                {
                    currentContext = currentContext with
                    {
                        Messages = currentContext.Messages
                            .Concat(result.Output)
                            .Append(new AgentMessage(
                                "tool",
                                ToolErrorPayload.CreateLoopLimit(functionCall.Name, loopReason),
                                SenderId: functionCall.Name))
                            .ToArray(),
                    };
                    continue;
                }
            }

            if (!toolCatalog.TryGet(functionCall.Name, out var tool))
            {
                tool = dynamicToolSource?.Tools.FirstOrDefault(t =>
                    string.Equals(t.Name, functionCall.Name, StringComparison.OrdinalIgnoreCase))!;
                if (tool is null)
                {
                    if (_terminateOnUnknownTool)
                    {
                        throw new InvalidOperationException(
                            $"The agent requested tool '{functionCall.Name}', but no matching tool was registered.");
                    }

                    accumulatedToolCalls++;
                    var availableToolNames = toolCatalog.Tools
                        .Select(static t => t.Name)
                        .Concat(dynamicToolSource?.Tools.Select(static t => t.Name) ?? []);
                    currentContext = currentContext with
                    {
                        Messages = currentContext.Messages
                            .Concat(result.Output)
                            .Append(new AgentMessage(
                                "tool",
                                ToolErrorPayload.CreateNotFound(functionCall.Name, availableToolNames),
                                SenderId: functionCall.Name))
                            .ToArray(),
                    };
                    continue;
                }
            }

            var approvalId = ToolApprovalEvaluator.CreateApprovalId(
                currentContext.SessionId,
                functionCall.Name,
                functionCall.ArgumentsJson,
                functionCall.CallId);

            var approvalRequest = new ToolApprovalRequest(
                ApprovalId: approvalId,
                SessionId: currentContext.SessionId,
                ToolName: functionCall.Name,
                ArgumentsJson: functionCall.ArgumentsJson,
                RequestedAt: DateTimeOffset.UtcNow,
                CallId: functionCall.CallId);

            if (traceSink is not null)
            {
                await traceSink.RecordAsync(new RunTraceRecord(
                    RunId: currentContext.SessionId,
                    SessionId: currentContext.SessionId,
                    EventKind: RunEventKind.ToolRequested,
                    RecordedAt: approvalRequest.RequestedAt,
                    ToolName: functionCall.Name,
                    RelatedId: functionCall.CallId,
                    PayloadJson: functionCall.ArgumentsJson), cancellationToken).ConfigureAwait(false);
            }

            var policyDecision = await ToolApprovalEvaluator.EvaluateAsync(
                approvalRequest,
                currentContext.Services,
                cancellationToken).ConfigureAwait(false);

            if (policyDecision.Status == ToolApprovalStatus.Pending)
            {
                var pendingApproval = new PendingToolApproval(approvalId, approvalRequest, policyDecision);
                if (traceSink is not null)
                {
                    await traceSink.RecordAsync(new RunTraceRecord(
                        RunId: currentContext.SessionId,
                        SessionId: currentContext.SessionId,
                        EventKind: RunEventKind.ApprovalRequested,
                        RecordedAt: DateTimeOffset.UtcNow,
                        ToolName: functionCall.Name,
                        RelatedId: approvalId,
                        PayloadJson: functionCall.ArgumentsJson), cancellationToken).ConfigureAwait(false);
                }

                throw new ToolApprovalRequiredException(pendingApproval);
            }

            if (policyDecision.Status == ToolApprovalStatus.Rejected)
            {
                if (traceSink is not null)
                {
                    await traceSink.RecordAsync(new RunTraceRecord(
                        RunId: currentContext.SessionId,
                        SessionId: currentContext.SessionId,
                        EventKind: RunEventKind.ApprovalDecided,
                        RecordedAt: DateTimeOffset.UtcNow,
                        ToolName: functionCall.Name,
                        RelatedId: approvalId,
                        PayloadJson: policyDecision.Reason), cancellationToken).ConfigureAwait(false);
                }

                throw new InvalidOperationException(
                    $"Tool '{functionCall.Name}' was rejected by the approval policy. {policyDecision.Reason}".Trim());
            }

            var effectiveArguments = policyDecision.ModifiedArgumentsJson ?? functionCall.ArgumentsJson;
            var observation = new ToolCallObservation(
                functionCall.Name,
                effectiveArguments,
                functionCall.CallId,
                currentContext.SessionId,
                approvalRequest.RequestedAt);

            foreach (var observer in observers)
                await observer.OnToolCallingAsync(observation, cancellationToken).ConfigureAwait(false);

            var stopwatch = Stopwatch.StartNew();
            string? toolResult = null;
            Exception? toolException = null;
            var errorPolicy = ResolveErrorPolicy(functionCall.Name, policyRegistry);
            var retryPolicy = ResolveRetryPolicy(functionCall.Name, policyRegistry);

            using var activity = MyAgentsTelemetry.ActivitySource.StartActivity("agent.tool");
            activity?.SetTag("agent.session_id", currentContext.SessionId);
            activity?.SetTag("agent.tool.name", functionCall.Name);
            if (!string.IsNullOrWhiteSpace(functionCall.CallId))
                activity?.SetTag("agent.tool.call_id", functionCall.CallId);
            if (ExecutionEnvironmentContext.Current is { } toolEnvironment)
                activity?.SetTag("environment.isolation", toolEnvironment.Isolation.ToString());

            try
            {
                toolResult = await ToolRetryExecutor.ExecuteAsync(
                    functionCall.Name,
                    retryPolicy,
                    ct => tool.InvokeAsync(effectiveArguments, ct),
                    cancellationToken).ConfigureAwait(false);
                failureCounts.Remove(functionCall.Name);
                activity?.SetTag("agent.tool.success", true);
            }
            catch (OperationCanceledException ex)
            {
                toolException = ex;
                RecordToolFailure(activity, currentContext.SessionId, functionCall.Name, ex);
                throw;
            }
            catch (Exception ex) when (errorPolicy.Mode == ToolErrorMode.ReturnToModel)
            {
                toolException = ex;
                RecordToolFailure(activity, currentContext.SessionId, functionCall.Name, ex);

                var consecutive = failureCounts.TryGetValue(functionCall.Name, out var current) ? current + 1 : 1;
                failureCounts[functionCall.Name] = consecutive;
                if (errorPolicy.MaxConsecutiveErrors > 0 && consecutive >= errorPolicy.MaxConsecutiveErrors)
                    throw new ToolErrorBudgetExceededException(functionCall.Name, errorPolicy.MaxConsecutiveErrors, ex);

                toolResult = ToolErrorPayload.Create(functionCall.Name, ex, errorPolicy.IncludeDetails);
            }
            catch (Exception ex)
            {
                toolException = ex;
                RecordToolFailure(activity, currentContext.SessionId, functionCall.Name, ex);
                throw;
            }
            finally
            {
                stopwatch.Stop();
                activity?.SetTag("agent.tool.duration_ms", stopwatch.Elapsed.TotalMilliseconds);
                MyAgentsTelemetry.ToolCalls.Add(1,
                    new KeyValuePair<string, object?>("agent.session_id", currentContext.SessionId),
                    new KeyValuePair<string, object?>("agent.tool.name", functionCall.Name));
                MyAgentsTelemetry.ToolDuration.Record(stopwatch.Elapsed.TotalMilliseconds,
                    new KeyValuePair<string, object?>("agent.session_id", currentContext.SessionId),
                    new KeyValuePair<string, object?>("agent.tool.name", functionCall.Name));
                var resultObservation = new ToolResultObservation(observation, toolResult, toolException, stopwatch.Elapsed);

                if (traceSink is not null)
                {
                    await traceSink.RecordAsync(new RunTraceRecord(
                        RunId: currentContext.SessionId,
                        SessionId: currentContext.SessionId,
                        EventKind: RunEventKind.ToolCompleted,
                        RecordedAt: DateTimeOffset.UtcNow,
                        ToolName: functionCall.Name,
                        RelatedId: functionCall.CallId,
                        PayloadJson: toolException is null ? toolResult : toolException.Message), cancellationToken).ConfigureAwait(false);
                }

                foreach (var observer in observers)
                    await observer.OnToolCalledAsync(resultObservation, cancellationToken).ConfigureAwait(false);
            }

            accumulatedToolCalls++;

            currentContext = currentContext with
            {
                Messages = currentContext.Messages
                    .Concat(result.Output)
                    .Append(new AgentMessage("tool", toolResult ?? string.Empty, SenderId: functionCall.Name))
                    .ToArray(),
            };
        }

        throw new UnreachableException("Function-calling loop terminated unexpectedly.");
    }

    private static void RecordToolFailure(Activity? activity, string sessionId, string toolName, Exception exception)
    {
        activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
        activity?.SetTag("agent.tool.success", false);
        MyAgentsTelemetry.ToolErrors.Add(1,
            new KeyValuePair<string, object?>("agent.session_id", sessionId),
            new KeyValuePair<string, object?>("agent.tool.name", toolName));
    }

    private ToolErrorPolicy ResolveErrorPolicy(string toolName, ToolPolicyRegistry? registry)
    {
        if (registry is not null && registry.TryGet(toolName, out var policy) && policy.Error is not null)
            return policy.Error;

        return new ToolErrorPolicy(_toolErrorMode, _includeToolErrorDetails, _maxConsecutiveToolErrors);
    }

    private ToolRetryPolicy ResolveRetryPolicy(string toolName, ToolPolicyRegistry? registry)
    {
        if (registry is not null && registry.TryGet(toolName, out var policy) && policy.Retry is not null)
            return policy.Retry;

        return _defaultToolRetryPolicy ?? NoRetryPolicy;
    }

    private static readonly ToolRetryPolicy NoRetryPolicy = new();
}
