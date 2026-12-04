using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MyAgents.Core;
using MyAgents.Core.Execution;

namespace MyAgents.Runtime.Workers;

/// <summary>
/// Checkpoint state persisted when a conversational <see cref="IAgentSession"/> run
/// commits a mid-turn tool-round checkpoint or pauses for asynchronous human-in-the-loop tool approval.
/// </summary>
public sealed record ChatAgentRunCheckpoint(
    IReadOnlyList<AgentMessage> Messages,
    PendingToolApproval? PendingToolApproval = null,
    AgentTurnCheckpoint? TurnCheckpoint = null);

/// <summary>
/// Adapts a conversational <see cref="AgentDefinition"/> and <see cref="IAgentSessionFactory"/>
/// to the durable <see cref="IAgentRunHandler"/> contract, supporting mid-turn tool-round
/// checkpointing and exact asynchronous suspend/resume on <see cref="ToolApprovalRequiredException"/>.
/// </summary>
public sealed class ChatAgentRunHandler : IAgentRunHandler
{
    private readonly IAgentSessionFactory _sessionFactory;
    private readonly AgentDefinition _definition;
    private readonly JsonTypeInfo<IReadOnlyList<AgentMessage>> _messagesTypeInfo;
    private readonly JsonTypeInfo<ChatAgentRunCheckpoint> _checkpointTypeInfo;
    private readonly JsonTypeInfo<ToolApprovalDecision> _approvalDecisionTypeInfo;
    private readonly JsonTypeInfo<AgentTurnResult> _turnResultTypeInfo;

    /// <inheritdoc />
    public string HandlerId { get; }

    /// <summary>Creates a conversational agent run handler with explicit NativeAOT-safe JSON metadata.</summary>
    public ChatAgentRunHandler(
        string handlerId,
        IAgentSessionFactory sessionFactory,
        AgentDefinition definition,
        JsonTypeInfo<IReadOnlyList<AgentMessage>> messagesTypeInfo,
        JsonTypeInfo<ChatAgentRunCheckpoint> checkpointTypeInfo,
        JsonTypeInfo<ToolApprovalDecision> approvalDecisionTypeInfo,
        JsonTypeInfo<AgentTurnResult> turnResultTypeInfo)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handlerId);
        HandlerId = handlerId;
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        _messagesTypeInfo = messagesTypeInfo ?? throw new ArgumentNullException(nameof(messagesTypeInfo));
        _checkpointTypeInfo = checkpointTypeInfo ?? throw new ArgumentNullException(nameof(checkpointTypeInfo));
        _approvalDecisionTypeInfo = approvalDecisionTypeInfo ?? throw new ArgumentNullException(nameof(approvalDecisionTypeInfo));
        _turnResultTypeInfo = turnResultTypeInfo ?? throw new ArgumentNullException(nameof(turnResultTypeInfo));
    }

    /// <inheritdoc />
    public async ValueTask<AgentRunHandlerResult> ExecuteAsync(
        AgentRunContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        IReadOnlyList<AgentMessage> messages;
        TurnResumeState? resumeState = null;

        if (context.CheckpointJson is null)
        {
            messages = JsonSerializer.Deserialize(context.InputJson, _messagesTypeInfo)
                ?? throw new InvalidOperationException("The run input could not be deserialized to agent messages.");
        }
        else
        {
            var checkpoint = JsonSerializer.Deserialize(context.CheckpointJson, _checkpointTypeInfo)
                ?? throw new InvalidOperationException("The run checkpoint could not be deserialized.");

            ToolApprovalDecision? decision = null;
            if (context.ResumeInputJson is not null)
            {
                decision = JsonSerializer.Deserialize(context.ResumeInputJson, _approvalDecisionTypeInfo)
                    ?? throw new InvalidOperationException("The approval decision could not be deserialized.");
            }

            if (checkpoint.TurnCheckpoint is not null)
            {
                messages = checkpoint.Messages;
                resumeState = new TurnResumeState(checkpoint.TurnCheckpoint, decision);
            }
            else
            {
                if (decision is null || checkpoint.PendingToolApproval is null)
                {
                    throw new InvalidOperationException("A tool-approval decision is required to resume this chat run.");
                }

                var pending = checkpoint.PendingToolApproval;
                var effectiveArgs = decision.ModifiedArgumentsJson ?? pending.Request.ArgumentsJson;
                var resumeNotice = decision.Status == ToolApprovalStatus.Approved
                    ? $"[Approval granted by {decision.DecidedBy ?? "reviewer"} for tool '{pending.Request.ToolName}' with arguments: {effectiveArgs}]"
                    : $"[Approval rejected by {decision.DecidedBy ?? "reviewer"} for tool '{pending.Request.ToolName}'. Reason: {decision.Reason ?? "Not approved."}]";

                messages = [.. checkpoint.Messages, AgentMessage.FromText("system", resumeNotice)];
            }
        }

        var checkpointSink = new RunContextCheckpointSink(context, messages, _checkpointTypeInfo);

        await using var session = _sessionFactory.CreateSession(context.RunId, _definition);
        try
        {
            var result = await session.InvokeAsync(
                messages,
                turnContext =>
                {
                    turnContext.Capabilities.Set<ITurnCheckpointSink>(checkpointSink);
                    if (resumeState is not null)
                    {
                        turnContext.Capabilities.Set(resumeState);
                    }
                },
                cancellationToken).ConfigureAwait(false);
            return AgentRunHandlerResult.Completed(JsonSerializer.Serialize(result, _turnResultTypeInfo));
        }
        catch (ToolApprovalRequiredException exception)
        {
            var checkpoint = new ChatAgentRunCheckpoint(
                messages,
                exception.Approval,
                checkpointSink.LastCheckpoint);
            var checkpointJson = JsonSerializer.Serialize(checkpoint, _checkpointTypeInfo);
            var description = exception.Approval.Request.Reason ?? exception.Message;
            return AgentRunHandlerResult.WaitingForInput(checkpointJson, description);
        }
    }

    private sealed class RunContextCheckpointSink(
        AgentRunContext context,
        IReadOnlyList<AgentMessage> initialMessages,
        JsonTypeInfo<ChatAgentRunCheckpoint> checkpointTypeInfo) : ITurnCheckpointSink
    {
        public AgentTurnCheckpoint? LastCheckpoint { get; private set; }

        public async ValueTask SaveAsync(
            AgentTurnCheckpoint checkpoint,
            CancellationToken cancellationToken = default)
        {
            LastCheckpoint = checkpoint;
            var wrapper = new ChatAgentRunCheckpoint(
                initialMessages,
                checkpoint.PendingApproval,
                checkpoint);
            var json = JsonSerializer.Serialize(wrapper, checkpointTypeInfo);
            var saved = await context.SaveCheckpointAsync(json, cancellationToken).ConfigureAwait(false);
            if (!saved)
            {
                throw new InvalidOperationException(
                    $"Failed to persist mid-turn checkpoint for run '{context.RunId}' because the lease is no longer current.");
            }
        }
    }
}
