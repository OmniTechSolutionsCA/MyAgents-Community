using MyAgents.Core.Workflows;

namespace MyAgents.Tests;

/// <summary>State for <see cref="ReportWorkflow"/>.</summary>
public sealed record ReportState(string Step, string Research, string Draft);

/// <summary>
/// A workflow that researches, checkpoints, optionally crashes, and then drafts. Works with any
/// <see cref="IWorkflowCheckpointer"/>, so the same workflow can be resumed on SQLite or on the file system.
/// </summary>
public sealed class ReportWorkflow(IWorkflowCheckpointer checkpointer, bool failAfterResearch) : IWorkflow<ReportState>
{
    public string Id => "report-workflow";

    public int StateVersion => 1;

    public string? SessionId { get; private set; }

    public async ValueTask RunAsync(IWorkflowSession<ReportState> session, CancellationToken cancellationToken = default)
    {
        SessionId = session.SessionId;

        if (session.State.Step == "start")
        {
            var research = await session.CallAgentAsync(
                "researcher",
                AgentTestKit.UserMessage("research: sea otters"),
                cancellationToken);
            session.State = session.State with
            {
                Step = "researched",
                Research = AgentTestKit.AssistantText(research),
            };
            await checkpointer.SaveAsync(session.CreateSnapshot(), cancellationToken);
        }

        if (session.State.Step == "researched")
        {
            if (failAfterResearch)
                throw new InvalidOperationException("Simulated crash after the research checkpoint.");

            var draft = await session.CallAgentAsync(
                "writer",
                AgentTestKit.UserMessage("draft: " + session.State.Research),
                cancellationToken);
            session.State = session.State with
            {
                Step = "done",
                Draft = AgentTestKit.AssistantText(draft),
            };
        }
    }
}
