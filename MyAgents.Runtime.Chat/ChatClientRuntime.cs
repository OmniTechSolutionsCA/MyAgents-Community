using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using MyAgents.Core;
using MyAgents.Core.Environments;
using MyAgents.Core.Execution;
using MyAgents.Core.Tools;

namespace MyAgents.Runtime.Chat;

/// <summary>
/// Creates MyAgents agents backed by any <see cref="IChatClient"/> provider.
/// </summary>
/// <remarks>
/// This Community runtime supports text and multimodal message forwarding, model selection,
/// schema-constrained structured output, true token-by-token streaming, and framework-managed
/// tool calls (including parallel execution) with the core approval and observation contracts.
/// </remarks>
public sealed class ChatClientRuntime : IAgentRuntime
{
    private readonly IChatClient _chatClient;
    private readonly ChatClientRuntimeOptions _options;

    /// <summary>Creates a runtime using the configured chat client and runtime options.</summary>
    public ChatClientRuntime(IChatClient chatClient, IOptions<ChatClientRuntimeOptions> options)
    {
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value ?? throw new ArgumentException("Runtime options are required.", nameof(options));
        if (_options.MaxToolRoundTrips < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxToolRoundTrips must be at least one.");
        if (_options.MaxOutputTokens is <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxOutputTokens must be greater than zero when specified.");
        _options.ToolOutputBudget?.Validate();
    }

    /// <inheritdoc />
    public IAgent CreateAgent(AgentDefinition definition, AgentAssembly assembly)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(assembly);

        var modelId = assembly.Capabilities
            .OfType<AgentModelCapability>()
            .LastOrDefault()?.ModelId
            ?? definition.Capabilities?.OfType<AgentModelCapability>().LastOrDefault()?.ModelId
            ?? _options.DefaultModelId;

        var toolChoice = assembly.Capabilities
            .OfType<AgentToolChoiceCapability>()
            .LastOrDefault()?.Choice
            ?? definition.Capabilities?.OfType<AgentToolChoiceCapability>().LastOrDefault()?.Choice
            ?? _options.DefaultToolChoice;

        return new ChatClientAgent(
            _chatClient,
            modelId,
            assembly.Prompts.Build(),
            assembly.Tools.Build(),
            assembly.ToolObservers.AsReadOnly(),
            _options,
            toolChoice);
    }

    private sealed class ChatClientAgent(
        IChatClient chatClient,
        string? modelId,
        string? systemPrompt,
        IReadOnlyList<ITool> tools,
        IReadOnlyList<IToolCallObserver> observers,
        ChatClientRuntimeOptions options,
        AgentToolChoice? defaultToolChoice) : IAgent
    {
        private readonly ITool[] _staticTools = tools.ToArray();

        private readonly AITool[] _modelTools = tools
            .Select(static tool => (AITool)new ToolDeclaration(tool))
            .ToArray();

        private readonly FrozenDictionary<string, ITool> _toolsByName = tools
            .ToFrozenDictionary(static t => t.Name, StringComparer.OrdinalIgnoreCase);

        private sealed record ResolvedTools(AITool[] ModelTools, IReadOnlyDictionary<string, ITool> ToolsByName);

        private static readonly ToolRetryPolicy NoRetryPolicy = new();

        public async ValueTask<AgentTurnResult> InvokeAsync(
            AgentTurnContext context,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(context);
            var resolvedTools = ResolveTools(context);

            var checkpointSink = context.Capabilities.TryGet<ITurnCheckpointSink>(out var sink) ? sink : null;
            var resumeState = context.Capabilities.TryGet<TurnResumeState>(out var resume) ? resume : null;
            if (resumeState is not null)
            {
                TurnCheckpointPayloadVersion.EnsureReadable(resumeState.Checkpoint);
                TurnCheckpointValidator.Validate(resumeState.Checkpoint);
            }
            // RFC 0013: the journal of tool calls that started or completed before this turn resumed.
            var journal = checkpointSink is null ? null : new TurnJournal(resumeState?.Checkpoint.Journal);
            var budget = await ResolveExecutionBudgetAsync(context, cancellationToken).ConfigureAwait(false);
            budget?.Validate();

            using var budgetCts = budget?.MaxDuration is { } maxDuration
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            if (budgetCts is not null && budget?.MaxDuration is { } timeout)
                budgetCts.CancelAfter(timeout);
            var effectiveCt = budgetCts?.Token ?? cancellationToken;

            using var turnActivity = MyAgentsTelemetry.ActivitySource.StartActivity("agent.turn");
            turnActivity?.SetTag("agent.session_id", context.SessionId);
            if (!string.IsNullOrWhiteSpace(modelId))
                turnActivity?.SetTag("agent.model", modelId);

            var history = resumeState is null
                ? BuildMessages(context.Messages)
                : BuildHistoryFromCheckpoint(resumeState.Checkpoint);
            var startRound = resumeState?.Checkpoint.CompletedRounds ?? 0;
            var requestOptions = BuildChatOptions(context, resolvedTools.ModelTools);
            var started = Stopwatch.GetTimestamp();

            // W2: a resumed turn continues from the budget it had already spent.
            var toolCallCount = resumeState?.Checkpoint.ToolCallCount ?? 0;
            var failureCounts = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var loopPolicy = options.DefaultToolLoopPolicy;
            var loopGuard = loopPolicy is null ? null : new ToolLoopGuard(loopPolicy);
            long? promptTokens = resumeState?.Checkpoint.PromptTokens;
            long? completionTokens = resumeState?.Checkpoint.CompletionTokens;
            var turnSucceeded = false;
            // RFC 0016: one reducer per turn, applied at each round boundary so both the next provider request and the
            // checkpoint that captures it are bounded.
            var toolOutput = new ToolOutputBudgetApplier(
                options.ToolOutputBudget,
                resumeState?.Checkpoint.ReducedToolCallIds);

            try
            {
                if (resumeState?.Checkpoint.PendingApproval is not null)
                {
                    var resumedCalls = await ResumePendingApprovalAsync(
                        context,
                        resumeState,
                        history,
                        failureCounts,
                        resolvedTools.ToolsByName,
                        checkpointSink,
                        budget,
                        toolCallCount,
                        promptTokens,
                        completionTokens,
                        toolOutput,
                        journal,
                        effectiveCt).ConfigureAwait(false);
                    toolCallCount += resumedCalls;
                    startRound++;
                }

                var interruptedCalls = FindInterruptedToolCalls(resumeState, history);

                for (var round = startRound; round <= options.MaxToolRoundTrips; round++)
                {
                    CheckDurationBudget(budget, started);

                    FunctionCallContent[] functionCalls;
                    if (interruptedCalls is not null)
                    {
                        // RFC 0013: the previous attempt died inside this round. Its calls are already in history, so they
                        // are retried as recorded instead of asking the model to issue them again under new call ids.
                        functionCalls = interruptedCalls;
                        interruptedCalls = null;
                    }
                    else
                    {
                        ChatResponse response;
                        try
                        {
                            response = await chatClient.GetResponseAsync(history, requestOptions, effectiveCt)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (budgetCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
                        {
                            ThrowBudgetExceeded(
                                ExecutionBudgetKind.Duration,
                                budget!.MaxDuration!.Value.TotalMilliseconds,
                                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                            throw;
                        }

                        context.Capabilities.Set(ExtractProviderSignal(response));
                        ValidateProviderUsage(response.Usage);
                        promptTokens = AddTokenCounts(promptTokens, response.Usage?.InputTokenCount);
                        completionTokens = AddTokenCounts(completionTokens, response.Usage?.OutputTokenCount);
                        CheckTokenBudget(budget, promptTokens, completionTokens);

                        var message = response.Messages.LastOrDefault()
                            ?? throw new InvalidOperationException("The configured chat client returned no response message.");
                        history.Add(message);

                        functionCalls = ExtractFunctionCalls(message);
                        if (functionCalls.Length == 0)
                        {
                            var output = ToAgentMessage(message);
                            turnSucceeded = true;
                            return new AgentTurnResult(
                                [output],
                                new AgentTurnTelemetry(
                                    Stopwatch.GetElapsedTime(started),
                                    toolCallCount,
                                    ToTelemetryTokenCount(promptTokens),
                                    ToTelemetryTokenCount(completionTokens),
                                    modelId)
                                {
                                    ToolOutputCharsElided = toolOutput.ElidedCharacters,
                                });
                        }

                        if (round == options.MaxToolRoundTrips)
                            throw new InvalidOperationException(
                                $"The chat client exceeded the configured tool round-trip limit of {options.MaxToolRoundTrips}.");

                        if (!TryApplyLoopPolicy(loopGuard, loopPolicy, functionCalls, history, requestOptions))
                            continue;
                    }

                    CheckToolCallBudget(budget, toolCallCount, functionCalls.Length);

                    int executed;
                    try
                    {
                        executed = await ExecuteToolCallsAsync(
                                context,
                                functionCalls,
                                history,
                                failureCounts,
                                resolvedTools.ToolsByName,
                                effectiveCt,
                                journal,
                                journal is null || checkpointSink is null
                                    ? null
                                    : ct => FlushJournalAsync(checkpointSink, history, round, promptTokens, completionTokens, toolCallCount, journal, ct))
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (budgetCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
                    {
                        ThrowBudgetExceeded(
                            ExecutionBudgetKind.Duration,
                            budget!.MaxDuration!.Value.TotalMilliseconds,
                            Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                        throw;
                    }
                    catch (ToolApprovalRequiredException exception) when (checkpointSink is not null)
                    {
                        var suspendCheckpoint = CreateCheckpoint(
                            history,
                            round,
                            promptTokens,
                            completionTokens,
                            toolCallCount,
                            exception.Approval,
                            exception.Approval.Request.CallId,
                            journal: journal,
                            reducedToolCallIds: toolOutput.ReducedCallIdsSnapshot,
                            boundary: AgentTurnCheckpointBoundary.ApprovalSuspended);
                        await checkpointSink.SaveAsync(suspendCheckpoint, cancellationToken).ConfigureAwait(false);
                        throw;
                    }

                    toolCallCount += executed;
                    await toolOutput.ApplyAsync(history, round + 1, effectiveCt).ConfigureAwait(false);

                    if (checkpointSink is not null)
                    {
                        var roundCheckpoint = CreateCheckpoint(
                            history, round + 1, promptTokens, completionTokens, toolCallCount,
                            journal: journal, reducedToolCallIds: toolOutput.ReducedCallIdsSnapshot,
                            boundary: AgentTurnCheckpointBoundary.RoundCompleted);
                        await checkpointSink.SaveAsync(roundCheckpoint, cancellationToken).ConfigureAwait(false);
                    }
                }

                throw new InvalidOperationException("The chat client runtime did not complete the turn.");
            }
            catch (Exception ex)
            {
                // The agent.turn span is the only turn span without TelemetryFeature, so a failed
                // turn must not end with an Unset status while the turn-errors metric says failure.
                turnActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                throw;
            }
            finally
            {
                RecordTurnTelemetry(started, promptTokens, completionTokens, turnSucceeded, modelId);
            }
        }

        public async IAsyncEnumerable<AgentTurnResult> InvokeStreamingAsync(
            AgentTurnContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(context);
            var resolvedTools = ResolveTools(context);

            var checkpointSink = context.Capabilities.TryGet<ITurnCheckpointSink>(out var sink) ? sink : null;
            var resumeState = context.Capabilities.TryGet<TurnResumeState>(out var resume) ? resume : null;
            if (resumeState is not null)
            {
                TurnCheckpointPayloadVersion.EnsureReadable(resumeState.Checkpoint);
                TurnCheckpointValidator.Validate(resumeState.Checkpoint);
            }
            // RFC 0013: the journal of tool calls that started or completed before this turn resumed.
            var journal = checkpointSink is null ? null : new TurnJournal(resumeState?.Checkpoint.Journal);

            // W1: the streaming path enforces the same execution budget as the non-streaming path (RFC 0004).
            var budget = await ResolveExecutionBudgetAsync(context, cancellationToken).ConfigureAwait(false);
            budget?.Validate();

            using var budgetCts = budget?.MaxDuration is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            if (budgetCts is not null && budget?.MaxDuration is { } timeout)
                budgetCts.CancelAfter(timeout);
            var effectiveCt = budgetCts?.Token ?? cancellationToken;

            var history = resumeState is null
                ? BuildMessages(context.Messages)
                : BuildHistoryFromCheckpoint(resumeState.Checkpoint);
            var startRound = resumeState?.Checkpoint.CompletedRounds ?? 0;
            var requestOptions = BuildChatOptions(context, resolvedTools.ModelTools);
            var started = Stopwatch.GetTimestamp();

            // W2: a resumed turn continues from the budget it had already spent.
            var toolCallCount = resumeState?.Checkpoint.ToolCallCount ?? 0;
            var failureCounts = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var loopPolicy = options.DefaultToolLoopPolicy;
            var loopGuard = loopPolicy is null ? null : new ToolLoopGuard(loopPolicy);
            long? promptTokens = resumeState?.Checkpoint.PromptTokens;
            long? completionTokens = resumeState?.Checkpoint.CompletionTokens;
            var toolOutput = new ToolOutputBudgetApplier(
                options.ToolOutputBudget,
                resumeState?.Checkpoint.ReducedToolCallIds);

            if (resumeState?.Checkpoint.PendingApproval is not null)
            {
                var resumedCalls = await ResumePendingApprovalAsync(
                    context,
                    resumeState,
                    history,
                    failureCounts,
                    resolvedTools.ToolsByName,
                    checkpointSink,
                    budget,
                    toolCallCount,
                    promptTokens,
                    completionTokens,
                    toolOutput,
                    journal,
                    effectiveCt).ConfigureAwait(false);
                toolCallCount += resumedCalls;
                startRound++;
            }

            var interruptedCalls = FindInterruptedToolCalls(resumeState, history);

            for (var round = startRound; round <= options.MaxToolRoundTrips; round++)
            {
                CheckDurationBudget(budget, started);

                FunctionCallContent[] functionCalls;
                if (interruptedCalls is not null)
                {
                    // RFC 0013: retry the calls of the round the previous attempt died in, as recorded.
                    functionCalls = interruptedCalls;
                    interruptedCalls = null;
                }
                else
                {
                    var updates = new List<ChatResponseUpdate>();
                    var currentRole = ChatRole.Assistant;
                    string? pendingText = null;
                    string? pendingRole = null;

                    AgentTurnResult CreateTextChunk(string role, string text)
                        => new(
                            [AgentMessage.FromText(role, text)],
                            new AgentTurnTelemetry(
                                Stopwatch.GetElapsedTime(started),
                                toolCallCount,
                                ToTelemetryTokenCount(promptTokens),
                                ToTelemetryTokenCount(completionTokens),
                                modelId)
                            {
                                ToolOutputCharsElided = toolOutput.ElidedCharacters,
                            });

                    var stream = GuardStreamingResponseAsync(
                        chatClient.GetStreamingResponseAsync(history, requestOptions, effectiveCt),
                        budgetCts,
                        budget,
                        started,
                        cancellationToken);
                    await foreach (var update in stream.ConfigureAwait(false))
                    {
                        updates.Add(update);
                        if (update.Role.HasValue)
                        {
                            currentRole = update.Role.Value;
                        }

                        if (!string.IsNullOrEmpty(update.Text))
                        {
                            if (pendingText is not null)
                                yield return CreateTextChunk(pendingRole!, pendingText);
                            pendingText = update.Text;
                            pendingRole = MapRoleToString(currentRole);
                        }
                    }

                    var response = updates.ToChatResponse();
                    context.Capabilities.Set(ExtractProviderSignal(response));
                    ValidateProviderUsage(response.Usage);
                    promptTokens = AddTokenCounts(promptTokens, response.Usage?.InputTokenCount);
                    completionTokens = AddTokenCounts(completionTokens, response.Usage?.OutputTokenCount);
                    CheckTokenBudget(budget, promptTokens, completionTokens);

                    if (pendingText is not null)
                    {
                        // Hold the final text chunk until this round's usage is known so the last emitted chunk
                        // carries the cumulative token totals (fold semantics use the final chunk's telemetry).
                        yield return CreateTextChunk(pendingRole!, pendingText);
                        pendingText = null;
                    }

                    var message = response.Messages.LastOrDefault();
                    if (message is not null)
                    {
                        history.Add(message);
                    }

                    functionCalls = ExtractFunctionCalls(message);

                    if (functionCalls.Length == 0)
                    {
                        yield break;
                    }

                    if (round == options.MaxToolRoundTrips)
                        throw new InvalidOperationException(
                            $"The chat client exceeded the configured tool round-trip limit of {options.MaxToolRoundTrips}.");

                    if (!TryApplyLoopPolicy(loopGuard, loopPolicy, functionCalls, history, requestOptions))
                        continue;
                }

                CheckToolCallBudget(budget, toolCallCount, functionCalls.Length);

                int executed;
                try
                {
                    executed = await ExecuteToolCallsAsync(
                            context,
                            functionCalls,
                            history,
                            failureCounts,
                            resolvedTools.ToolsByName,
                            effectiveCt,
                            journal,
                            journal is null || checkpointSink is null
                                ? null
                                : ct => FlushJournalAsync(checkpointSink, history, round, promptTokens, completionTokens, toolCallCount, journal, ct))
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (budgetCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
                {
                    ThrowBudgetExceeded(
                        ExecutionBudgetKind.Duration,
                        budget!.MaxDuration!.Value.TotalMilliseconds,
                        Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    throw;
                }
                catch (ToolApprovalRequiredException exception) when (checkpointSink is not null)
                {
                    var suspendCheckpoint = CreateCheckpoint(
                        history,
                        round,
                        promptTokens,
                        completionTokens,
                        toolCallCount,
                        exception.Approval,
                        exception.Approval.Request.CallId,
                        journal: journal,
                        reducedToolCallIds: toolOutput.ReducedCallIdsSnapshot,
                        boundary: AgentTurnCheckpointBoundary.ApprovalSuspended);
                    await checkpointSink.SaveAsync(suspendCheckpoint, cancellationToken).ConfigureAwait(false);
                    throw;
                }

                toolCallCount += executed;
                await toolOutput.ApplyAsync(history, round + 1, effectiveCt).ConfigureAwait(false);

                if (checkpointSink is not null)
                {
                    var roundCheckpoint = CreateCheckpoint(
                        history, round + 1, promptTokens, completionTokens, toolCallCount,
                        journal: journal, reducedToolCallIds: toolOutput.ReducedCallIdsSnapshot,
                        boundary: AgentTurnCheckpointBoundary.RoundCompleted);
                    await checkpointSink.SaveAsync(roundCheckpoint, cancellationToken).ConfigureAwait(false);
                }
            }

            throw new InvalidOperationException("The chat client runtime did not complete the turn.");
        }

        /// <summary>
        /// Relays model streaming updates while converting a duration-budget cancellation into
        /// <see cref="ExecutionBudgetExceededException"/>. Yielding from a helper keeps the iterator's try/catch legal.
        /// </summary>
        private static async IAsyncEnumerable<ChatResponseUpdate> GuardStreamingResponseAsync(
            IAsyncEnumerable<ChatResponseUpdate> source,
            CancellationTokenSource? budgetCancellation,
            ExecutionBudget? budget,
            long startedAt,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken callerCancellation)
        {
            await using var enumerator = source.GetAsyncEnumerator(callerCancellation);
            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (budgetCancellation is { IsCancellationRequested: true } && !callerCancellation.IsCancellationRequested)
                {
                    ThrowBudgetExceeded(
                        ExecutionBudgetKind.Duration,
                        budget!.MaxDuration!.Value.TotalMilliseconds,
                        Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
                    throw;
                }

                if (!hasNext)
                    yield break;

                yield return enumerator.Current;
            }
        }

        public void Dispose()
        {
        }

        private static bool TryApplyLoopPolicy(
            ToolLoopGuard? loopGuard,
            ToolLoopPolicy? loopPolicy,
            FunctionCallContent[] functionCalls,
            List<ChatMessage> history,
            ChatOptions requestOptions)
        {
            if (loopGuard is null || loopPolicy is null)
                return true;

            string? reason = null;
            string? blockedTool = null;
            foreach (var call in functionCalls)
            {
                var arguments = (call.Arguments is null || call.Arguments.Count == 0)
                    ? "{}"
                    : JsonSerializer.Serialize(call.Arguments);
                var callReason = loopGuard.Record(call.Name, arguments);
                if (callReason is not null && reason is null)
                {
                    reason = callReason;
                    blockedTool = call.Name;
                }
            }

            if (reason is null || loopPolicy.ExitBehavior == ToolLoopExitBehavior.Continue)
                return true;

            if (loopPolicy.ExitBehavior == ToolLoopExitBehavior.Error)
                throw new ToolLoopLimitExceededException(blockedTool!, reason);

            requestOptions.ToolMode = ChatToolMode.None;
            foreach (var call in functionCalls)
            {
                history.Add(new ChatMessage(
                    ChatRole.Tool,
                    [new FunctionResultContent(call.CallId, ToolErrorPayload.CreateLoopLimit(call.Name, reason))]));
            }

            return false;
        }

        /// <summary>
        /// The tool calls of a round that was interrupted before its results were checkpointed (RFC 0013): the resumed
        /// history ends with the assistant message that issued them, and some have no result. They must be retried as
        /// recorded. Asking the model again would send it a tool call with no result, which providers reject, and any
        /// reissued call would carry a new call id and therefore a new operation id.
        /// </summary>
        private static FunctionCallContent[]? FindInterruptedToolCalls(TurnResumeState? resumeState, List<ChatMessage> history)
        {
            // A turn suspended for approval resumes through its own path.
            if (resumeState is null || resumeState.Checkpoint.PendingApproval is not null)
                return null;

            for (var index = history.Count - 1; index >= 0; index--)
            {
                var message = history[index];
                if (message.Role == ChatRole.Tool)
                    continue;

                var calls = ExtractFunctionCalls(message);
                if (calls.Length == 0)
                    return null;

                var answered = new HashSet<string>(StringComparer.Ordinal);
                for (var later = index + 1; later < history.Count; later++)
                {
                    foreach (var content in history[later].Contents)
                    {
                        if (content is FunctionResultContent result)
                            answered.Add(result.CallId);
                    }
                }

                var pending = calls.Where(call => !answered.Contains(call.CallId)).ToArray();
                return pending.Length == 0 ? null : pending;
            }

            return null;
        }

        private static FunctionCallContent[] ExtractFunctionCalls(ChatMessage? message)
        {
            if (message?.Contents is null || message.Contents.Count == 0)
                return [];

            List<FunctionCallContent>? calls = null;
            for (var i = 0; i < message.Contents.Count; i++)
            {
                if (message.Contents[i] is FunctionCallContent call && !call.InformationalOnly)
                {
                    calls ??= new List<FunctionCallContent>();
                    calls.Add(call);
                }
            }

            return calls is null ? [] : calls.ToArray();
        }

        private List<ChatMessage> BuildMessages(IReadOnlyList<AgentMessage> messages)
        {
            var hasSystemPrompt = !string.IsNullOrWhiteSpace(systemPrompt);
            var history = new List<ChatMessage>(messages.Count + (hasSystemPrompt ? 1 : 0));
            if (hasSystemPrompt)
                history.Add(new ChatMessage(ChatRole.System, systemPrompt));

            for (var i = 0; i < messages.Count; i++)
            {
                history.Add(ToChatMessage(messages[i]));
            }
            return history;
        }

        private ResolvedTools ResolveTools(AgentTurnContext context)
        {
            var dynamicSource = context.Services.GetService<IDynamicToolSource>();
            if (dynamicSource is null)
                return new ResolvedTools(_modelTools, _toolsByName);

            var dynamicTools = dynamicSource.Tools;
            if (dynamicTools.Count == 0)
                return new ResolvedTools(_modelTools, _toolsByName);

            var combined = new List<ITool>(_staticTools.Length + dynamicTools.Count);
            var map = new Dictionary<string, ITool>(StringComparer.OrdinalIgnoreCase);
            foreach (var tool in _staticTools)
            {
                combined.Add(tool);
                map[tool.Name] = tool;
            }

            foreach (var tool in dynamicTools)
            {
                if (tool is null || map.ContainsKey(tool.Name))
                    continue;

                map[tool.Name] = tool;
                combined.Add(tool);
            }

            var modelTools = combined
                .Select(static tool => (AITool)new ToolDeclaration(tool))
                .ToArray();
            return new ResolvedTools(modelTools, map);
        }

        private ChatOptions BuildChatOptions(AgentTurnContext context, AITool[] modelTools)
        {
            ChatResponseFormat? responseFormat = null;
            if (context.Capabilities.TryGet<AgentResponseFormat>(out var agentFormat))
            {
                responseFormat = agentFormat switch
                {
                    AgentResponseFormat.JsonSchemaFormat schemaFormat =>
                        ChatResponseFormat.ForJsonSchema(
                            schemaFormat.ParsedSchema,
                            schemaFormat.SchemaName,
                            schemaFormat.SchemaDescription),
                    AgentResponseFormat.JsonObjectFormat =>
                        ChatResponseFormat.Json,
                    _ => null,
                };
            }

            return new ChatOptions
            {
                ModelId = modelId,
                Temperature = options.Temperature,
                MaxOutputTokens = options.MaxOutputTokens,
                Tools = modelTools.Length == 0 ? null : modelTools,
                ToolMode = ResolveToolMode(context, modelTools.Length),
                ResponseFormat = responseFormat,
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    ["SessionId"] = context.SessionId,
                },
            };
        }

        private ChatToolMode? ResolveToolMode(AgentTurnContext context, int toolCount)
        {
            if (toolCount == 0)
                return null;

            var choice = context.Capabilities.TryGet<AgentToolChoice>(out var perTurn)
                ? perTurn
                : defaultToolChoice;

            return choice switch
            {
                null => null,
                AgentToolChoice.NoneChoice => ChatToolMode.None,
                AgentToolChoice.RequiredChoice => ChatToolMode.RequireAny,
                AgentToolChoice.SpecificToolChoice specific => ChatToolMode.RequireSpecific(specific.ToolName),
                _ => ChatToolMode.Auto,
            };
        }

        private readonly record struct ApprovedToolInvocation(
            int SlotIndex,
            string CallId,
            ITool Tool,
            string EffectiveArguments,
            DateTimeOffset RequestedAt,
            string OperationId);

        private async ValueTask<int> ExecuteToolCallsAsync(
            AgentTurnContext context,
            FunctionCallContent[] functionCalls,
            List<ChatMessage> history,
            ConcurrentDictionary<string, int> failureCounts,
            IReadOnlyDictionary<string, ITool> toolsByName,
            CancellationToken cancellationToken,
            TurnJournal? journal = null,
            Func<CancellationToken, ValueTask>? flushJournal = null)
        {
            var traceSink = context.Services.GetService<IRunTraceSink>();
            var results = new (string CallId, object? Result)[functionCalls.Length];
            var approvedWork = new List<ApprovedToolInvocation>(functionCalls.Length);
            PendingToolApproval? pendingApproval = null;
            var evaluatedCount = 0;

            // Phase 1: validate, resolve tools, and evaluate approvals in deterministic order before executing any tool.
            for (var i = 0; i < functionCalls.Length; i++)
            {
                var call = functionCalls[i];
                if (call.Exception is not null)
                    throw new InvalidOperationException($"The model returned an invalid call for tool '{call.Name}'.", call.Exception);

                if (string.IsNullOrWhiteSpace(call.CallId))
                    throw new InvalidOperationException($"The model returned tool '{call.Name}' without a call ID.");

                if (!toolsByName.TryGetValue(call.Name, out var tool))
                {
                    if (options.TerminateOnUnknownTool)
                        throw new InvalidOperationException($"The model requested unknown tool '{call.Name}'.");

                    results[i] = (call.CallId, ToolErrorPayload.CreateNotFound(call.Name, toolsByName.Keys));
                    evaluatedCount++;
                    continue;
                }

                var arguments = (call.Arguments is null || call.Arguments.Count == 0) ? "{}" : JsonSerializer.Serialize(call.Arguments);
                var requestedAt = DateTimeOffset.UtcNow;
                var approvalId = ToolApprovalEvaluator.CreateApprovalId(
                    context.SessionId,
                    tool.Name,
                    arguments,
                    call.CallId);
                var approvalRequest = new ToolApprovalRequest(
                    approvalId,
                    context.SessionId,
                    tool.Name,
                    arguments,
                    requestedAt,
                    call.CallId);

                if (traceSink is not null)
                {
                    await traceSink.RecordAsync(new RunTraceRecord(
                        RunId: context.SessionId,
                        SessionId: context.SessionId,
                        EventKind: RunEventKind.ToolRequested,
                        RecordedAt: requestedAt,
                        ToolName: tool.Name,
                        RelatedId: call.CallId,
                        PayloadJson: arguments), cancellationToken).ConfigureAwait(false);
                }

                var decision = await ToolApprovalEvaluator.EvaluateAsync(
                    approvalRequest,
                    context.Services,
                    cancellationToken).ConfigureAwait(false);

                if (decision.Status == ToolApprovalStatus.Pending)
                {
                    if (traceSink is not null)
                    {
                        await traceSink.RecordAsync(new RunTraceRecord(
                            RunId: context.SessionId,
                            SessionId: context.SessionId,
                            EventKind: RunEventKind.ApprovalRequested,
                            RecordedAt: DateTimeOffset.UtcNow,
                            ToolName: tool.Name,
                            RelatedId: approvalId,
                            PayloadJson: arguments), cancellationToken).ConfigureAwait(false);
                    }

                    pendingApproval = new PendingToolApproval(approvalId, approvalRequest, decision);
                    break;
                }

                if (decision.Status == ToolApprovalStatus.Rejected)
                {
                    if (traceSink is not null)
                    {
                        await traceSink.RecordAsync(new RunTraceRecord(
                            RunId: context.SessionId,
                            SessionId: context.SessionId,
                            EventKind: RunEventKind.ApprovalDecided,
                            RecordedAt: DateTimeOffset.UtcNow,
                            ToolName: tool.Name,
                            RelatedId: approvalId,
                            PayloadJson: decision.Reason), cancellationToken).ConfigureAwait(false);
                    }

                    throw new InvalidOperationException($"Tool '{tool.Name}' was rejected by the approval policy. {decision.Reason}".Trim());
                }

                var effectiveArguments = decision.ModifiedArgumentsJson ?? arguments;
                string operationId = string.Empty;
                if (journal is not null)
                {
                    if (journal.TryGetCompleted(call.CallId, out var completedEntry))
                    {
                        // RFC 0013: the call already ran (before a crash or a resumed turn). Reuse its result and do
                        // not invoke the tool, ask for approval again, or spend another tool-call budget slot.
                        results[i] = (call.CallId, ToResultPayload(completedEntry.ContentParts, completedEntry.ResultText));
                        evaluatedCount++;
                        continue;
                    }

                    operationId = journal.OperationIdFor(call.CallId, CreateToolOperationId(context, call.CallId));
                    journal.Start(call.CallId, tool.Name, arguments, operationId);
                }

                approvedWork.Add(new ApprovedToolInvocation(i, call.CallId, tool, effectiveArguments, requestedAt, operationId));
                evaluatedCount++;
            }

            // Phase 2: execute all approved calls in parallel up to MaxParallelToolCalls.
            if (approvedWork.Count > 0)
            {
                if (flushJournal is not null && journal is { HasUncheckpointedChanges: true })
                    await flushJournal(cancellationToken).ConfigureAwait(false);

                if (options.MaxParallelToolCalls == 1 || approvedWork.Count == 1)
                {
                    foreach (var work in approvedWork)
                    {
                        var payload = await ExecuteApprovedToolAsync(
                            context,
                            work.Tool,
                            work.CallId,
                            work.EffectiveArguments,
                            work.RequestedAt,
                            traceSink,
                            failureCounts,
                            work.OperationId,
                            cancellationToken).ConfigureAwait(false);
                        results[work.SlotIndex] = (work.CallId, payload);
                    }
                }
                else if (options.MaxParallelToolCalls > 1)
                {
                    using var throttle = new SemaphoreSlim(options.MaxParallelToolCalls, options.MaxParallelToolCalls);
                    var tasks = new Task<(int SlotIndex, string CallId, object? Result)>[approvedWork.Count];
                    for (var i = 0; i < approvedWork.Count; i++)
                    {
                        tasks[i] = ExecuteThrottledApprovedToolAsync(context, approvedWork[i], throttle, traceSink, failureCounts, cancellationToken);
                    }

                    var completed = await Task.WhenAll(tasks).ConfigureAwait(false);
                    foreach (var item in completed)
                    {
                        results[item.SlotIndex] = (item.CallId, item.Result);
                    }
                }
                else
                {
                    var tasks = new Task<(int SlotIndex, string CallId, object? Result)>[approvedWork.Count];
                    for (var i = 0; i < approvedWork.Count; i++)
                    {
                        var work = approvedWork[i];
                        tasks[i] = ExecuteApprovedSlotAsync(context, work, traceSink, failureCounts, cancellationToken);
                    }

                    var completed = await Task.WhenAll(tasks).ConfigureAwait(false);
                    foreach (var item in completed)
                    {
                        results[item.SlotIndex] = (item.CallId, item.Result);
                    }
                }
            }

            if (journal is not null)
            {
                foreach (var work in approvedWork)
                    RecordJournalCompletion(journal, work.CallId, results[work.SlotIndex].Result);
            }

            for (var i = 0; i < evaluatedCount; i++)
            {
                var (callId, contents) = results[i];
                history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, contents)]));
            }

            if (pendingApproval is not null)
            {
                throw new ToolApprovalRequiredException(pendingApproval);
            }

            return evaluatedCount;
        }

        private async Task<(int SlotIndex, string CallId, object? Result)> ExecuteApprovedSlotAsync(
            AgentTurnContext context,
            ApprovedToolInvocation work,
            IRunTraceSink? traceSink,
            ConcurrentDictionary<string, int> failureCounts,
            CancellationToken cancellationToken)
        {
            var payload = await ExecuteApprovedToolAsync(
                context,
                work.Tool,
                work.CallId,
                work.EffectiveArguments,
                work.RequestedAt,
                traceSink,
                failureCounts,
                work.OperationId,
                cancellationToken).ConfigureAwait(false);
            return (work.SlotIndex, work.CallId, payload);
        }

        private async Task<(int SlotIndex, string CallId, object? Result)> ExecuteThrottledApprovedToolAsync(
            AgentTurnContext context,
            ApprovedToolInvocation work,
            SemaphoreSlim throttle,
            IRunTraceSink? traceSink,
            ConcurrentDictionary<string, int> failureCounts,
            CancellationToken cancellationToken)
        {
            await throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await ExecuteApprovedSlotAsync(context, work, traceSink, failureCounts, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                throttle.Release();
            }
        }

        /// <summary>
        /// Stable idempotency key for a tool call: a durable run's session id is its run id, so the same call replayed
        /// after a crash produces the same key and an external system can deduplicate it (RFC 0013).
        /// </summary>
        private static string CreateToolOperationId(AgentTurnContext context, string callId)
            => $"{context.SessionId}:{callId}";

        /// <summary>
        /// Persists the journal <em>before</em> the round's tools execute, so a crash mid-call leaves a record that the
        /// call may have happened together with the operation ID a retry must reuse (RFC 0013).
        /// </summary>
        private static async ValueTask FlushJournalAsync(
            ITurnCheckpointSink sink,
            List<ChatMessage> history,
            int round,
            long? promptTokens,
            long? completionTokens,
            int toolCallCount,
            TurnJournal journal,
            CancellationToken cancellationToken,
            PendingToolApproval? pendingApproval = null,
            string? pendingToolCallId = null)
        {
            var checkpoint = CreateCheckpoint(
                history,
                round,
                promptTokens,
                completionTokens,
                toolCallCount,
                pendingApproval,
                pendingToolCallId,
                journal,
                boundary: AgentTurnCheckpointBoundary.ToolIntent);
            await sink.SaveAsync(checkpoint, cancellationToken).ConfigureAwait(false);
            journal.MarkCheckpointed();
        }

        /// <summary>Serializes a journalled result back into the shape a tool result takes in history.</summary>
        private static object? ToResultPayload(IReadOnlyList<AgentContent>? contentParts, string? resultText)
            => contentParts is { Count: > 0 } parts
                ? parts.Select(MapPartToAIContent).ToList()
                : resultText;

        /// <summary>Records a finished call in the journal so a later resume reuses its result.</summary>
        private static void RecordJournalCompletion(TurnJournal journal, string callId, object? payload)
        {
            if (payload is IReadOnlyList<AIContent> aiContents && aiContents.Count > 0)
            {
                var agentParts = aiContents.Select(MapAIContentToAgentPart).ToList();
                journal.Complete(callId, ToolContentText.Summarize(agentParts), agentParts);
                return;
            }

            journal.Complete(callId, payload?.ToString(), contentParts: null);
        }

        private async ValueTask<object?> ExecuteApprovedToolAsync(
            AgentTurnContext context,
            ITool tool,
            string callId,
            string effectiveArguments,
            DateTimeOffset requestedAt,
            IRunTraceSink? traceSink,
            ConcurrentDictionary<string, int> failureCounts,
            string operationId,
            CancellationToken cancellationToken)
        {
            var observation = new ToolCallObservation(tool.Name, effectiveArguments, callId, context.SessionId, requestedAt);
            foreach (var observer in observers)
                await observer.OnToolCallingAsync(observation, cancellationToken).ConfigureAwait(false);

            var policyRegistry = context.Services.GetService<ToolPolicyRegistry>();
            var errorPolicy = ResolveErrorPolicy(tool.Name, policyRegistry);
            var retryPolicy = ResolveRetryPolicy(tool.Name, policyRegistry);

            var stopwatch = Stopwatch.StartNew();
            string? result = null;
            object? payload = null;
            Exception? failure = null;

            using var toolInvocation = AgentToolContext.Push(new AgentToolInvocation
            {
                RunId = context.SessionId,
                CallId = callId,
                ToolName = tool.Name,
                OperationId = string.IsNullOrWhiteSpace(operationId)
                    ? CreateToolOperationId(context, callId)
                    : operationId,
            });

            using var activity = MyAgentsTelemetry.ActivitySource.StartActivity("agent.tool");
            activity?.SetTag("agent.session_id", context.SessionId);
            activity?.SetTag("agent.tool.name", tool.Name);
            if (!string.IsNullOrWhiteSpace(callId))
                activity?.SetTag("agent.tool.call_id", callId);
            if (ExecutionEnvironmentContext.Current is { } toolEnvironment)
                activity?.SetTag("environment.isolation", toolEnvironment.Isolation.ToString());

            try
            {
                if (tool is IContentTool contentTool)
                {
                    var parts = await ToolRetryExecutor.ExecuteAsync(
                        tool.Name,
                        retryPolicy,
                        ct => contentTool.InvokeContentAsync(effectiveArguments, ct),
                        cancellationToken).ConfigureAwait(false);
                    payload = MapContents(parts);
                    result = ToolContentText.Summarize(parts);
                }
                else
                {
                    result = await ToolRetryExecutor.ExecuteAsync(
                        tool.Name,
                        retryPolicy,
                        ct => tool.InvokeAsync(effectiveArguments, ct),
                        cancellationToken).ConfigureAwait(false);
                    payload = result;
                }

                failureCounts.TryRemove(tool.Name, out _);
                activity?.SetTag("agent.tool.success", true);
                return payload;
            }
            catch (OperationCanceledException exception)
            {
                failure = exception;
                RecordToolFailure(activity, context.SessionId, tool.Name, exception);
                throw;
            }
            catch (Exception exception) when (errorPolicy.Mode == ToolErrorMode.ReturnToModel)
            {
                failure = exception;
                RecordToolFailure(activity, context.SessionId, tool.Name, exception);
                var consecutive = failureCounts.AddOrUpdate(tool.Name, 1, static (_, current) => current + 1);
                if (errorPolicy.MaxConsecutiveErrors > 0 && consecutive >= errorPolicy.MaxConsecutiveErrors)
                    throw new ToolErrorBudgetExceededException(tool.Name, errorPolicy.MaxConsecutiveErrors, exception);

                return ToolErrorPayload.Create(tool.Name, exception, errorPolicy.IncludeDetails);
            }
            catch (Exception exception)
            {
                failure = exception;
                RecordToolFailure(activity, context.SessionId, tool.Name, exception);
                throw;
            }
            finally
            {
                stopwatch.Stop();
                activity?.SetTag("agent.tool.duration_ms", stopwatch.Elapsed.TotalMilliseconds);
                MyAgentsTelemetry.ToolCalls.Add(1,
                    new KeyValuePair<string, object?>("agent.session_id", context.SessionId),
                    new KeyValuePair<string, object?>("agent.tool.name", tool.Name));
                MyAgentsTelemetry.ToolDuration.Record(stopwatch.Elapsed.TotalMilliseconds,
                    new KeyValuePair<string, object?>("agent.session_id", context.SessionId),
                    new KeyValuePair<string, object?>("agent.tool.name", tool.Name));

                if (traceSink is not null)
                {
                    await traceSink.RecordAsync(new RunTraceRecord(
                        RunId: context.SessionId,
                        SessionId: context.SessionId,
                        EventKind: RunEventKind.ToolCompleted,
                        RecordedAt: DateTimeOffset.UtcNow,
                        ToolName: tool.Name,
                        RelatedId: callId,
                        PayloadJson: failure is null ? result : failure.Message), cancellationToken).ConfigureAwait(false);
                }

                var completed = new ToolResultObservation(observation, result, failure, stopwatch.Elapsed);
                foreach (var observer in observers)
                    await observer.OnToolCalledAsync(completed, cancellationToken).ConfigureAwait(false);
            }
        }

        private async ValueTask<int> ResumePendingApprovalAsync(
            AgentTurnContext context,
            TurnResumeState resumeState,
            List<ChatMessage> history,
            ConcurrentDictionary<string, int> failureCounts,
            IReadOnlyDictionary<string, ITool> toolsByName,
            ITurnCheckpointSink? checkpointSink,
            ExecutionBudget? budget,
            int toolCallCount,
            long? promptTokens,
            long? completionTokens,
            ToolOutputBudgetApplier toolOutput,
            TurnJournal? journal,
            CancellationToken cancellationToken)
        {
            var pending = resumeState.Checkpoint.PendingApproval
                ?? throw new InvalidOperationException("Cannot resume approval without a pending approval record.");
            var decision = resumeState.ApprovalDecision
                ?? throw new InvalidOperationException("A tool-approval decision is required to resume a suspended turn.");
            var callId = resumeState.Checkpoint.PendingToolCallId
                ?? pending.Request.CallId
                ?? pending.ApprovalId;

            var executedCount = 0;

            ValueTask FlushResumeJournalAsync(
                CancellationToken ct,
                PendingToolApproval? pendingApproval = null,
                string? pendingCallId = null)
                => journal is null || checkpointSink is null
                    ? ValueTask.CompletedTask
                    : FlushJournalAsync(
                        checkpointSink,
                        history,
                        resumeState.Checkpoint.CompletedRounds,
                        promptTokens,
                        completionTokens,
                        toolCallCount + executedCount,
                        journal,
                        ct,
                        pendingApproval,
                        pendingCallId);

            if (decision.Status == ToolApprovalStatus.Approved)
            {
                if (!toolsByName.TryGetValue(pending.Request.ToolName, out var tool))
                    throw new InvalidOperationException($"Approved tool '{pending.Request.ToolName}' is no longer registered.");

                // W2: the approved call is a tool call and must pass the same budget check as any other.
                CheckToolCallBudget(budget, toolCallCount, 1);

                var effectiveArgs = decision.ModifiedArgumentsJson ?? pending.Request.ArgumentsJson;
                var traceSink = context.Services.GetService<IRunTraceSink>();
                object? payload;
                if (journal is not null && journal.TryGetCompleted(callId, out var completedEntry))
                {
                    // Completed-call replay: reuse the recorded result instead of invoking the tool again.
                    payload = ToResultPayload(completedEntry.ContentParts, completedEntry.ResultText);
                }
                else
                {
                    var operationId = journal is null
                        ? CreateToolOperationId(context, callId)
                        : journal.OperationIdFor(callId, CreateToolOperationId(context, callId));
                    if (journal is not null)
                    {
                        journal.Start(callId, tool.Name, effectiveArgs, operationId);
                        await FlushResumeJournalAsync(cancellationToken, pending, callId).ConfigureAwait(false);
                    }

                    payload = await ExecuteApprovedToolAsync(
                        context,
                        tool,
                        callId,
                        effectiveArgs,
                        DateTimeOffset.UtcNow,
                        traceSink,
                        failureCounts,
                        operationId,
                        cancellationToken).ConfigureAwait(false);

                    if (journal is not null)
                        RecordJournalCompletion(journal, callId, payload);
                }

                if (!history.Any(m => m.Contents.OfType<FunctionResultContent>()
                        .Any(result => string.Equals(result.CallId, callId, StringComparison.Ordinal))))
                {
                    history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, payload)]));
                }

                executedCount = 1;
            }
            else
            {
                var reason = JsonEncodedText.Encode(decision.Reason ?? "Not approved.");
                var toolName = JsonEncodedText.Encode(pending.Request.ToolName);
                var rejectionPayload = $"{{\"error\":\"approval_rejected\",\"tool\":\"{toolName}\",\"reason\":\"{reason}\"}}";
                history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, rejectionPayload)]));
            }

            var remainingCalls = ExtractUnansweredFunctionCalls(history);
            if (remainingCalls.Length > 0)
            {
                CheckToolCallBudget(budget, (long)toolCallCount + executedCount, remainingCalls.Length);
                try
                {
                    executedCount += await ExecuteToolCallsAsync(
                        context,
                        remainingCalls,
                        history,
                        failureCounts,
                        toolsByName,
                        cancellationToken,
                        journal,
                        journal is null || checkpointSink is null
                            ? null
                            : ct => FlushResumeJournalAsync(ct)).ConfigureAwait(false);
                }
                catch (ToolApprovalRequiredException exception) when (checkpointSink is not null)
                {
                    await toolOutput.ApplyAsync(history, resumeState.Checkpoint.CompletedRounds + 1, cancellationToken)
                        .ConfigureAwait(false);
                    var chainedSuspend = CreateCheckpoint(
                        history,
                        resumeState.Checkpoint.CompletedRounds,
                        promptTokens,
                        completionTokens,
                        toolCallCount + executedCount,
                        exception.Approval,
                        exception.Approval.Request.CallId,
                        journal: journal,
                        reducedToolCallIds: toolOutput.ReducedCallIdsSnapshot,
                        boundary: AgentTurnCheckpointBoundary.ApprovalSuspended);
                    await checkpointSink.SaveAsync(chainedSuspend, cancellationToken).ConfigureAwait(false);
                    throw;
                }
            }

            await toolOutput.ApplyAsync(history, resumeState.Checkpoint.CompletedRounds + 1, cancellationToken)
                .ConfigureAwait(false);

            if (checkpointSink is not null)
            {
                var postResumeCheckpoint = CreateCheckpoint(
                    history,
                    resumeState.Checkpoint.CompletedRounds + 1,
                    promptTokens,
                    completionTokens,
                    toolCallCount + executedCount,
                    journal: journal,
                    reducedToolCallIds: toolOutput.ReducedCallIdsSnapshot,
                    boundary: AgentTurnCheckpointBoundary.RoundCompleted);
                await checkpointSink.SaveAsync(postResumeCheckpoint, cancellationToken).ConfigureAwait(false);
            }

            return executedCount;
        }

        private static FunctionCallContent[] ExtractUnansweredFunctionCalls(List<ChatMessage> history)
        {
            var lastAssistantIndex = -1;
            for (var i = history.Count - 1; i >= 0; i--)
            {
                if (history[i].Role == ChatRole.Assistant)
                {
                    lastAssistantIndex = i;
                    break;
                }
            }

            if (lastAssistantIndex < 0)
                return [];

            var assistantCalls = ExtractFunctionCalls(history[lastAssistantIndex]);
            if (assistantCalls.Length == 0)
                return [];

            var answeredCallIds = new HashSet<string>(StringComparer.Ordinal);
            for (var i = lastAssistantIndex + 1; i < history.Count; i++)
            {
                foreach (var content in history[i].Contents)
                {
                    if (content is FunctionResultContent fr && !string.IsNullOrEmpty(fr.CallId))
                    {
                        answeredCallIds.Add(fr.CallId);
                    }
                }
            }

            return assistantCalls
                .Where(c => !answeredCallIds.Contains(c.CallId))
                .ToArray();
        }

        private static List<ChatMessage> BuildHistoryFromCheckpoint(AgentTurnCheckpoint checkpoint)
        {
            var history = new List<ChatMessage>(checkpoint.Transcript.Count);
            foreach (var entry in checkpoint.Transcript)
            {
                var role = MapRole(entry.Role);
                var contents = new List<AIContent>();
                if (!string.IsNullOrEmpty(entry.Text))
                {
                    contents.Add(new TextContent(entry.Text));
                }

                if (entry.ToolCalls is { Count: > 0 })
                {
                    foreach (var tc in entry.ToolCalls)
                    {
                        Dictionary<string, object?>? parsedArgs = null;
                        if (!string.IsNullOrWhiteSpace(tc.ArgumentsJson))
                        {
                            using var doc = JsonDocument.Parse(tc.ArgumentsJson);
                            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                            {
                                parsedArgs = new Dictionary<string, object?>(StringComparer.Ordinal);
                                foreach (var prop in doc.RootElement.EnumerateObject())
                                {
                                    parsedArgs[prop.Name] = prop.Value.Clone();
                                }
                            }
                        }

                        contents.Add(new FunctionCallContent(tc.CallId, tc.Name, parsedArgs));
                    }
                }

                if (entry.ToolResults is { Count: > 0 })
                {
                    foreach (var tr in entry.ToolResults)
                    {
                        object? resultPayload = tr.ContentParts is { Count: > 0 } parts
                            ? parts.Select(MapPartToAIContent).ToList()
                            : tr.ResultText;
                        contents.Add(new FunctionResultContent(tr.CallId, resultPayload));
                    }
                }

                history.Add(new ChatMessage(role, contents));
            }

            // RFC 0013: a call that completed after the last checkpoint but before it could be written is replayed from
            // the journal instead of being invoked again.
            if (checkpoint.Journal is { Count: > 0 } journal)
            {
                var answered = history
                    .SelectMany(message => message.Contents.OfType<FunctionResultContent>())
                    .Select(result => result.CallId)
                    .ToHashSet(StringComparer.Ordinal);

                foreach (var entry in journal)
                {
                    if (entry.State != AgentTurnJournalState.Completed || !answered.Add(entry.CallId))
                        continue;

                    history.Add(new ChatMessage(
                        ChatRole.Tool,
                        [new FunctionResultContent(entry.CallId, ToResultPayload(entry.ContentParts, entry.ResultText))]));
                }
            }

            return history;
        }

        private static AgentTurnCheckpoint CreateCheckpoint(
            List<ChatMessage> history,
            int completedRounds,
            long? promptTokens = null,
            long? completionTokens = null,
            int toolCallCount = 0,
            PendingToolApproval? pendingApproval = null,
            string? pendingToolCallId = null,
            TurnJournal? journal = null,
            IReadOnlyList<string>? reducedToolCallIds = null,
            AgentTurnCheckpointBoundary boundary = AgentTurnCheckpointBoundary.Unspecified)
        {
            var transcript = new List<AgentTurnCheckpointMessage>(history.Count);
            foreach (var msg in history)
            {
                List<AgentTurnCheckpointToolCall>? toolCalls = null;
                List<AgentTurnCheckpointToolResult>? toolResults = null;
                string? text = null;

                foreach (var content in msg.Contents)
                {
                    switch (content)
                    {
                        case TextContent tc when !string.IsNullOrEmpty(tc.Text):
                            text = text is null ? tc.Text : text + tc.Text;
                            break;
                        case FunctionCallContent fc:
                            toolCalls ??= [];
                            var argsJson = (fc.Arguments is null || fc.Arguments.Count == 0)
                                ? "{}"
                                : JsonSerializer.Serialize(fc.Arguments);
                            toolCalls.Add(new AgentTurnCheckpointToolCall(fc.CallId, fc.Name, argsJson));
                            break;
                        case FunctionResultContent fr:
                            toolResults ??= [];
                            if (fr.Result is IReadOnlyList<AIContent> aiContents && aiContents.Count > 0)
                            {
                                var agentParts = aiContents.Select(MapAIContentToAgentPart).ToList();
                                toolResults.Add(new AgentTurnCheckpointToolResult(
                                    fr.CallId,
                                    ToolContentText.Summarize(agentParts),
                                    agentParts));
                            }
                            else
                            {
                                toolResults.Add(new AgentTurnCheckpointToolResult(fr.CallId, fr.Result?.ToString()));
                            }
                            break;
                    }
                }

                transcript.Add(new AgentTurnCheckpointMessage(
                    MapRoleToString(msg.Role),
                    text,
                    toolCalls,
                    toolResults));
            }

            // Payload version 2 is the version that carries a tool-call journal. A turn without journal entries keeps
            // writing version 1, so a 2.0.0 node reading the checkpoint sees exactly the shape it wrote (RFC 0013 §7).
            var persistJournal = journal is { IsEmpty: false };
            return new AgentTurnCheckpoint(
                Version: persistJournal ? TurnCheckpointPayloadVersion.WithJournal : TurnCheckpointPayloadVersion.WithoutJournal,
                CompletedRounds: completedRounds,
                Transcript: transcript,
                PendingApproval: pendingApproval,
                PendingToolCallId: pendingToolCallId,
                PromptTokens: promptTokens,
                CompletionTokens: completionTokens,
                ToolCallCount: toolCallCount,
                Journal: persistJournal ? journal!.Snapshot : null)
            {
                ReducedToolCallIds = reducedToolCallIds,
                Boundary = boundary,
            };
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

            return new ToolErrorPolicy(
                options.ToolErrorMode,
                options.IncludeToolErrorDetails,
                options.MaxConsecutiveToolErrors);
        }

        private ToolRetryPolicy ResolveRetryPolicy(string toolName, ToolPolicyRegistry? registry)
        {
            if (registry is not null && registry.TryGet(toolName, out var policy) && policy.Retry is not null)
                return policy.Retry;

            return options.DefaultToolRetryPolicy ?? NoRetryPolicy;
        }

        private static List<AIContent> MapContents(IReadOnlyList<AgentContent> parts)
        {
            var contents = new List<AIContent>(parts.Count);
            for (var i = 0; i < parts.Count; i++)
            {
                contents.Add(MapPartToAIContent(parts[i]));
            }
            return contents;
        }

        private static ChatMessage ToChatMessage(AgentMessage message)
        {
            var role = MapRole(message.Role);
            if (message.ContentParts is not { Count: > 0 } parts)
                return new ChatMessage(role, message.Content);

            var contents = new List<AIContent>(parts.Count);
            for (var i = 0; i < parts.Count; i++)
            {
                contents.Add(MapPartToAIContent(parts[i]));
            }
            return new ChatMessage(role, contents);
        }

        private static AgentContent MapAIContentToAgentPart(AIContent content) => content switch
        {
            TextContent text => new TextAgentContent(text.Text ?? string.Empty),
            DataContent data when data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                => new ImageAgentContent(data.Data.ToArray(), data.MediaType),
            DataContent data => new DataAgentContent(data.Data.ToArray(), data.MediaType),
            _ => new TextAgentContent(content.ToString() ?? string.Empty),
        };

        private static AIContent MapPartToAIContent(AgentContent part) => part switch
        {
            TextAgentContent text => new TextContent(text.Text),
            ImageAgentContent image => new DataContent(image.Data, image.MediaType),
            DataAgentContent data => new DataContent(data.Data, data.MediaType),
            AudioAgentContent audio => new DataContent(audio.Data, audio.MediaType),
            VideoAgentContent video => new DataContent(video.Data, video.MediaType),
            DocumentAgentContent document => new DataContent(document.Data, document.MediaType),
            UriImageAgentContent uriImage => new TextContent(uriImage.Uri.ToString()),
            _ => new TextContent(part.ToString() ?? string.Empty),
        };

        private static AgentMessage ToAgentMessage(ChatMessage message)
            => AgentMessage.FromText(
                MapRoleToString(message.Role),
                string.Join("\n", message.Contents.OfType<TextContent>().Select(static content => content.Text)));

        private static StructuredOutputProviderSignal ExtractProviderSignal(ChatResponse response)
        {
            var finishReason = response.FinishReason?.Value
                ?? FindAdditionalProperty(response.AdditionalProperties, "finish_reason", "finishReason")
                ?? FindRawProperty(response.RawRepresentation, "finish_reason", "finishReason");
            var stopReason = FindAdditionalProperty(response.AdditionalProperties, "stop_reason", "stopReason")
                ?? FindRawProperty(response.RawRepresentation, "stop_reason", "stopReason");
            var errorCode = FindAdditionalProperty(response.AdditionalProperties, "error_code", "errorCode", "error_type", "errorType")
                ?? FindRawProperty(response.RawRepresentation, "error_code", "errorCode", "error_type", "errorType");
            var errorMessage = FindAdditionalProperty(response.AdditionalProperties, "error", "error_message", "errorMessage");

            foreach (var message in response.Messages)
            {
                finishReason ??= FindAdditionalProperty(message.AdditionalProperties, "finish_reason", "finishReason");
                stopReason ??= FindAdditionalProperty(message.AdditionalProperties, "stop_reason", "stopReason");
                errorCode ??= FindAdditionalProperty(message.AdditionalProperties, "error_code", "errorCode", "error_type", "errorType");
                errorMessage ??= FindAdditionalProperty(message.AdditionalProperties, "error", "error_message", "errorMessage");
            }

            return new StructuredOutputProviderSignal(finishReason, stopReason, errorCode, errorMessage);
        }

        private static string? FindRawProperty(object? rawRepresentation, params string[] names)
        {
            if (rawRepresentation is JsonElement element && element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    foreach (var name in names)
                    {
                        if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                            continue;

                        return property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString()
                            : property.Value.ToString();
                    }
                }
            }

            if (rawRepresentation is IReadOnlyDictionary<string, object?> dictionary)
            {
                foreach (var pair in dictionary)
                {
                    foreach (var name in names)
                    {
                        if (!string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                            continue;

                        return pair.Value?.ToString();
                    }
                }
            }

            return null;
        }

        private static string? FindAdditionalProperty(AdditionalPropertiesDictionary? properties, params string[] names)
        {
            if (properties is null)
                return null;

            foreach (var pair in properties)
            {
                foreach (var name in names)
                {
                    if (!string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                        continue;

                    return pair.Value switch
                    {
                        null => null,
                        JsonElement element when element.ValueKind == JsonValueKind.String => element.GetString(),
                        JsonElement element => element.ToString(),
                        _ => pair.Value.ToString(),
                    };
                }
            }

            return null;
        }

        private static ChatRole MapRole(string role) => role.ToLowerInvariant() switch
        {
            "system" => ChatRole.System,
            "assistant" => ChatRole.Assistant,
            "tool" => ChatRole.Tool,
            _ => ChatRole.User,
        };

        private static string MapRoleToString(ChatRole role)
        {
            if (role == ChatRole.Assistant) return "assistant";
            if (role == ChatRole.User) return "user";
            if (role == ChatRole.System) return "system";
            if (role == ChatRole.Tool) return "tool";
            return role.Value.ToLowerInvariant();
        }

        private async ValueTask<ExecutionBudget?> ResolveExecutionBudgetAsync(
            AgentTurnContext context,
            CancellationToken cancellationToken)
        {
            if (context.Capabilities.TryGet<ExecutionBudget>(out var perTurn))
                return perTurn;

            if (options.TenantContextAccessor?.Current is { } tenant &&
                options.TenantQuotaProvider is not null)
            {
                var quota = await options.TenantQuotaProvider
                    .GetQuotaAsync(tenant.TenantId, cancellationToken)
                    .ConfigureAwait(false);
                if (quota?.DefaultBudget is { } tenantBudget)
                    return tenantBudget;
            }

            return options.DefaultExecutionBudget;
        }

        private static void CheckDurationBudget(ExecutionBudget? budget, long startedTimestamp)
        {
            if (budget?.MaxDuration is { } maxDuration)
            {
                var elapsed = Stopwatch.GetElapsedTime(startedTimestamp);
                if (elapsed > maxDuration)
                {
                    ThrowBudgetExceeded(ExecutionBudgetKind.Duration, maxDuration.TotalMilliseconds, elapsed.TotalMilliseconds);
                }
            }
        }

        private static void CheckTokenBudget(ExecutionBudget? budget, long? promptTokens, long? completionTokens)
        {
            if (budget?.MaxTotalTokens is { } maxTokens)
            {
                var total = SaturatingAdd(promptTokens ?? 0, completionTokens ?? 0);
                if (total > maxTokens)
                {
                    ThrowBudgetExceeded(ExecutionBudgetKind.Tokens, maxTokens, total);
                }
            }
        }

        private static void CheckToolCallBudget(ExecutionBudget? budget, long currentToolCalls, long upcomingCalls)
        {
            if (budget?.MaxToolCalls is { } maxCalls)
            {
                var observed = currentToolCalls + upcomingCalls;
                if (observed > maxCalls)
                {
                    ThrowBudgetExceeded(ExecutionBudgetKind.ToolCalls, maxCalls, observed);
                }
            }
        }

        private static void ThrowBudgetExceeded(ExecutionBudgetKind kind, double limit, double observed)
        {
            MyAgentsTelemetry.TurnBudgetExceeded.Add(1,
                new KeyValuePair<string, object?>("agent.budget.kind", kind.ToString().ToLowerInvariant()));
            throw new ExecutionBudgetExceededException(kind, limit, observed);
        }

        private static void RecordTurnTelemetry(
            long startedTimestamp,
            long? promptTokens,
            long? completionTokens,
            bool succeeded,
            string? modelId)
        {
            var tag = new KeyValuePair<string, object?>("agent.model", modelId ?? "default");
            MyAgentsTelemetry.TurnCalls.Add(1, tag);
            if (!succeeded)
                MyAgentsTelemetry.TurnErrors.Add(1, tag);
            MyAgentsTelemetry.TurnDuration.Record(Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds, tag);
            if (promptTokens is > 0)
                MyAgentsTelemetry.TurnPromptTokens.Add(promptTokens.Value, tag);
            if (completionTokens is > 0)
                MyAgentsTelemetry.TurnCompletionTokens.Add(completionTokens.Value, tag);
        }

        private static void ValidateProviderUsage(UsageDetails? usage)
        {
            if (usage is null)
                return;

            ValidateTokenCount(nameof(usage.InputTokenCount), usage.InputTokenCount);
            ValidateTokenCount(nameof(usage.OutputTokenCount), usage.OutputTokenCount);
            ValidateTokenCount(nameof(usage.TotalTokenCount), usage.TotalTokenCount);
            ValidateTokenCount(nameof(usage.CachedInputTokenCount), usage.CachedInputTokenCount);
            ValidateTokenCount(nameof(usage.ReasoningTokenCount), usage.ReasoningTokenCount);

            if (usage.AdditionalCounts is { } additionalCounts)
            {
                foreach (var pair in additionalCounts)
                    ValidateTokenCount(pair.Key, pair.Value);
            }
        }

        private static void ValidateTokenCount(string name, long? value)
        {
            if (value is < 0)
            {
                throw new InvalidOperationException(
                    $"The provider returned invalid usage metadata: {name} ({value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}) must be non-negative.");
            }
        }

        private static long? AddTokenCounts(long? current, long? next)
            => current is null && next is null ? null : SaturatingAdd(current ?? 0, next ?? 0);

        private static long SaturatingAdd(long left, long right)
        {
            if (right > 0 && left > long.MaxValue - right)
                return long.MaxValue;
            if (right < 0 && left < long.MinValue - right)
                return long.MinValue;
            return left + right;
        }

        private static int? ToTelemetryTokenCount(long? value)
            => value is null ? null : (int)Math.Clamp(value.Value, 0, int.MaxValue);
    }

    private sealed class ToolDeclaration(ITool tool) : AIFunction
    {
        private static readonly JsonElement s_defaultSchema = JsonSerializer.SerializeToElement(new { type = "object" });
        private readonly JsonElement _schema = ParseSchema(tool.ParametersSchemaJson);

        public override string Name => tool.Name;
        public override string Description => tool.Description ?? string.Empty;
        public override JsonElement JsonSchema => _schema;

        protected override ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
            => throw new NotSupportedException("Tool calls must be executed by the approval-checked MyAgents runtime loop.");

        private static JsonElement ParseSchema(string? schemaJson)
        {
            if (!string.IsNullOrWhiteSpace(schemaJson))
            {
                try
                {
                    return JsonSerializer.Deserialize<JsonElement>(schemaJson);
                }
                catch (JsonException)
                {
                    // Invalid optional metadata falls back to a permissive object schema.
                }
            }

            return s_defaultSchema;
        }
    }
}
