using MyAgents.Core;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class ToolApprovalIdentityTests
{
    private const string OriginalArguments = "{\"id\":1}";
    private const string OtherArguments = "{\"id\":2}";

    private static ToolApprovalRequest Request(string session = "session-a", string tool = "read", string arguments = OriginalArguments, string? call = "call-a", string? approvalId = null) =>
        new(approvalId ?? ToolApprovalEvaluator.CreateApprovalId(session, tool, arguments, call), session, tool, arguments, DateTimeOffset.UnixEpoch, call);

    [Test]
    public void Generated_identifiers_are_stable_and_bound_to_the_request()
    {
        var original = Request();
        Assert.That(Request().ApprovalId, Is.EqualTo(original.ApprovalId));
        Assert.That(Request(session: "session-b").ApprovalId, Is.Not.EqualTo(original.ApprovalId));
        Assert.That(Request(tool: "write").ApprovalId, Is.Not.EqualTo(original.ApprovalId));
        Assert.That(Request(arguments: OtherArguments).ApprovalId, Is.Not.EqualTo(original.ApprovalId));
        Assert.That(Request(call: "call-b").ApprovalId, Is.Not.EqualTo(original.ApprovalId));
    }

    [TestCase("session-b", "read", OriginalArguments, "call-a")]
    [TestCase("session-a", "write", OriginalArguments, "call-a")]
    [TestCase("session-a", "read", OtherArguments, "call-a")]
    [TestCase("session-a", "read", OriginalArguments, "call-b")]
    public async Task Once_approval_requires_the_original_invocation_identity(string session, string tool, string args, string call)
    {
        var original = Request(approvalId: "legacy");
        var store = new InMemoryToolApprovalStore();
        await store.SaveAsync(new PendingToolApproval(original.ApprovalId, original, ToolApprovalDecision.Approve("reviewer")));
        var incoming = Request(session, tool, args, call, approvalId: original.ApprovalId);
        var result = await EvaluateAsync(incoming, store);
        var preserved = await store.GetAsync(original.ApprovalId);
        Assert.That(result.Status, Is.EqualTo(ToolApprovalStatus.Pending));
        Assert.That(preserved?.Request, Is.EqualTo(original));
        Assert.That(preserved?.Decision.Status, Is.EqualTo(ToolApprovalStatus.Approved));
    }

    [TestCase(ApprovalScope.Once, false, false, false, ToolApprovalStatus.Approved)]
    [TestCase(ApprovalScope.SessionCall, false, false, false, ToolApprovalStatus.Approved)]
    [TestCase(ApprovalScope.SessionCall, false, false, true, ToolApprovalStatus.Pending)]
    [TestCase(ApprovalScope.SessionTool, false, false, true, ToolApprovalStatus.Approved)]
    [TestCase(ApprovalScope.SessionTool, false, true, false, ToolApprovalStatus.Pending)]
    [TestCase(ApprovalScope.SessionAlways, false, true, true, ToolApprovalStatus.Approved)]
    [TestCase(ApprovalScope.SessionAlways, true, false, false, ToolApprovalStatus.Pending)]
    [TestCase((ApprovalScope)99, false, false, false, ToolApprovalStatus.Pending)]
    public async Task Stored_decisions_respect_documented_scope(ApprovalScope scope, bool changeSession, bool changeTool, bool changeArguments, ToolApprovalStatus expected)
    {
        var original = Request(approvalId: "legacy");
        var store = new InMemoryToolApprovalStore();
        await store.SaveAsync(new PendingToolApproval(original.ApprovalId, original, ToolApprovalDecision.Approve("reviewer", scope: scope)));
        var incoming = Request(changeSession ? "session-b" : original.SessionId, changeTool ? "write" : original.ToolName, changeArguments ? OtherArguments : original.ArgumentsJson, approvalId: original.ApprovalId);
        var result = await EvaluateAsync(incoming, store);
        Assert.That(result.Status, Is.EqualTo(expected));
    }

    [Test]
    public async Task Legacy_approval_is_recovered_only_for_the_same_request()
    {
        var original = Request(approvalId: "call-a");
        var store = new InMemoryToolApprovalStore();
        var decision = ToolApprovalDecision.ApproveWithEdits(OtherArguments, "reviewer");
        await store.SaveAsync(new PendingToolApproval(original.ApprovalId, original, decision));
        Assert.That(await EvaluateAsync(Request(), store), Is.EqualTo(decision));
        Assert.That((await EvaluateAsync(Request(session: "session-b"), store)).Status, Is.EqualTo(ToolApprovalStatus.Pending));
        Assert.That((await EvaluateAsync(Request(arguments: OtherArguments), store)).Status, Is.EqualTo(ToolApprovalStatus.Pending));
        Assert.That((await store.GetAsync(original.ApprovalId))?.Request, Is.EqualTo(original));
    }

    [TestCase(ToolApprovalStatus.Pending)]
    [TestCase((ToolApprovalStatus)99)]
    public async Task Pending_or_unknown_stored_status_is_not_an_approval(ToolApprovalStatus status)
    {
        var stored = Request();
        var store = new InMemoryToolApprovalStore();
        await store.SaveAsync(new PendingToolApproval(stored.ApprovalId, stored, new ToolApprovalDecision(status, DateTimeOffset.UnixEpoch)));
        Assert.That((await EvaluateAsync(stored, store)).Status, Is.EqualTo(ToolApprovalStatus.Pending));
    }

    [Test]
    public async Task Rejected_approval_is_reused_only_for_the_matching_request()
    {
        var stored = Request(approvalId: "legacy");
        var store = new InMemoryToolApprovalStore();
        await store.SaveAsync(new PendingToolApproval(stored.ApprovalId, stored, ToolApprovalDecision.Reject("reviewer")));
        Assert.That((await EvaluateAsync(stored, store)).Status, Is.EqualTo(ToolApprovalStatus.Rejected));
        Assert.That((await EvaluateAsync(Request(session: "session-b", approvalId: stored.ApprovalId), store)).Status, Is.EqualTo(ToolApprovalStatus.Pending));
    }

    [Test]
    public async Task Argument_edited_approval_is_not_replayed_to_a_different_request()
    {
        var stored = Request(approvalId: "legacy");
        var store = new InMemoryToolApprovalStore();
        await store.SaveAsync(new PendingToolApproval(stored.ApprovalId, stored, ToolApprovalDecision.ApproveWithEdits(OtherArguments, "reviewer", scope: ApprovalScope.SessionAlways)));
        Assert.That((await EvaluateAsync(Request(tool: "write", approvalId: stored.ApprovalId), store)).Status, Is.EqualTo(ToolApprovalStatus.Pending));
    }

    [Test]
    public async Task Fallback_list_lookup_does_not_widen_a_once_approval()
    {
        var original = Request(call: null, approvalId: "a");
        var store = new InMemoryToolApprovalStore();
        await store.SaveAsync(new PendingToolApproval(original.ApprovalId, original, ToolApprovalDecision.Approve("reviewer")));
        var incoming = Request(call: null, approvalId: "b");
        Assert.That((await EvaluateAsync(incoming, store)).Status, Is.EqualTo(ToolApprovalStatus.Pending));
    }

    [Test]
    public async Task Generated_ids_preserve_independent_approval_records()
    {
        var original = Request();
        var incoming = Request(session: "session-b");
        var store = new InMemoryToolApprovalStore();
        await store.SaveAsync(new PendingToolApproval(original.ApprovalId, original, ToolApprovalDecision.Approve("reviewer")));
        Assert.That((await EvaluateAsync(incoming, store)).Status, Is.EqualTo(ToolApprovalStatus.Pending));
        Assert.That((await store.GetAsync(original.ApprovalId))?.Decision.Status, Is.EqualTo(ToolApprovalStatus.Approved));
        Assert.That((await store.GetAsync(incoming.ApprovalId))?.Decision.Status, Is.EqualTo(ToolApprovalStatus.Pending));
    }

    [Test]
    public async Task SessionCall_fallback_still_accepts_identical_arguments_in_the_same_session()
    {
        var original = Request(call: null, approvalId: "original");
        var store = new InMemoryToolApprovalStore();
        await store.SaveAsync(new PendingToolApproval(original.ApprovalId, original, ToolApprovalDecision.Approve("reviewer", scope: ApprovalScope.SessionCall)));
        Assert.That((await EvaluateAsync(Request(call: null, approvalId: "new"), store)).Status, Is.EqualTo(ToolApprovalStatus.Approved));
    }

    [Test]
    public async Task Once_approval_is_bound_to_optional_workflow_and_agent_identity()
    {
        var original = Request(approvalId: "legacy") with { WorkflowId = "workflow-a", AgentName = "agent-a" };
        var store = new InMemoryToolApprovalStore();
        await store.SaveAsync(new PendingToolApproval(original.ApprovalId, original, ToolApprovalDecision.Approve("reviewer")));
        Assert.That((await EvaluateAsync(original with { WorkflowId = "workflow-b" }, store)).Status, Is.EqualTo(ToolApprovalStatus.Pending));
        Assert.That((await EvaluateAsync(original with { AgentName = "agent-b" }, store)).Status, Is.EqualTo(ToolApprovalStatus.Pending));
    }

    private static ValueTask<ToolApprovalDecision> EvaluateAsync(ToolApprovalRequest request, IToolApprovalStore store) =>
        ToolApprovalEvaluator.EvaluateAsync(request, sessionMemory: null, approvalStore: store,
            policy: new RuleBasedToolApprovalPolicy().SetDefaultDecision(ToolApprovalDecision.Pending()), gate: null, auditSink: null);
}
