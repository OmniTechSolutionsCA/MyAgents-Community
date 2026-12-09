using System.Text.Json;
using MyAgents.Core;
using MyAgents.Core.Execution;

namespace MyAgentsApp;

/// <summary>
/// Durable run handler that executes one agent turn for a <c>{"prompt": "..."}</c> payload and completes the run
/// with a <c>{"reply": "..."}</c> output.
/// </summary>
internal sealed class AgentTurnRunHandler(IAgentSessionFactory sessionFactory) : IAgentRunHandler
{
    /// <summary>Handler identifier to use in <see cref="AgentRunRequest.HandlerId"/>.</summary>
    public const string Id = "agent-turn";

    public string HandlerId => Id;

    public async ValueTask<AgentRunHandlerResult> ExecuteAsync(
        AgentRunContext context,
        CancellationToken cancellationToken = default)
    {
        var input = JsonSerializer.Deserialize<AgentTurnInput>(context.InputJson, JsonSerializerOptions.Web);
        if (input is null || string.IsNullOrWhiteSpace(input.Prompt))
            throw new InvalidOperationException("Run input must be a JSON object with a non-empty 'prompt' property.");

        await using var session = sessionFactory.CreateSession(context.RunId, AgentDefinitionFactory.Create());
        var result = await session.InvokeAsync([AgentMessage.FromText("user", input.Prompt)], cancellationToken);

        var reply = string.Join(Environment.NewLine, result.Output.Select(message => message.Content));
        return AgentRunHandlerResult.Completed(JsonSerializer.Serialize(new AgentTurnOutput(reply), JsonSerializerOptions.Web));
    }

    private sealed record AgentTurnInput(string Prompt);

    private sealed record AgentTurnOutput(string Reply);
}
