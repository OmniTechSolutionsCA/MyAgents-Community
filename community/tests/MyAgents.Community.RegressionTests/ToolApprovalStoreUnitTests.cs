using System.Text.Json;
using MyAgents.Agents;
using MyAgents.Core;

namespace MyAgents.Tests;

/// <summary>
/// Persistent approval storage and the approval pipeline's use of it: stored decisions, argument-based lookup,
/// persistence of new decisions, the asynchronous gate, and the agent-level record of a denied call.
/// No model is needed: the evaluator is driven directly, and the agent case uses a scripted model.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class ToolApprovalStoreUnitTests
{
    private const string Session = "session-1";
    private const string Tool = "get_weather";
    private const string Args = """{"city":"Paris"}""";

    /// <summary>A policy that returns a fixed decision and counts how often it was asked.</summary>
    private sealed class CountingPolicy(ToolApprovalDecision decision) : IToolApprovalPolicy
    {
        public int Calls { get; private set; }

        public ValueTask<ToolApprovalDecision> DecideAsync(
            ToolApprovalRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult(decision);
        }
    }

    /// <summary>Keeps every audit record in memory.</summary>
    private sealed class RecordingAuditSink : IToolApprovalAuditSink
    {
        public List<ToolApprovalAuditRecord> Records { get; } = [];

        public ValueTask RecordAsync(ToolApprovalAuditRecord record, CancellationToken cancellationToken = default)
        {
            Records.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<ToolApprovalAuditRecord>> ListBySessionAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<ToolApprovalAuditRecord>>(
                Records.Where(r => r.SessionId == sessionId).ToList());

        public ValueTask<IReadOnlyList<ToolApprovalAuditRecord>> ListAllAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<ToolApprovalAuditRecord>>(Records.ToList());
    }

    private static ToolApprovalRequest Request(
        string approvalId,
        string args = Args,
        string? callId = null,
        string session = Session,
        DateTimeOffset? requestedAt = null) =>
        new(approvalId, session, Tool, args, requestedAt ?? DateTimeOffset.UtcNow, CallId: callId);

    [Test]
    public async Task Store_SaveGetAndList_ReplacesByIdAndOrdersBySession()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var store = new InMemoryToolApprovalStore();
        var t0 = DateTimeOffset.Parse("2026-01-01T10:00:00Z");

        await store.SaveAsync(new PendingToolApproval("a1", Request("a1", requestedAt: t0.AddMinutes(2)), ToolApprovalDecision.Pending()), ct);
        await store.SaveAsync(new PendingToolApproval("a2", Request("a2", requestedAt: t0.AddMinutes(1)), ToolApprovalDecision.Pending()), ct);
        await store.SaveAsync(new PendingToolApproval("a3", Request("a3", session: "session-2", requestedAt: t0), ToolApprovalDecision.Pending()), ct);

        // Saving under an existing ID replaces the record.
        await store.SaveAsync(new PendingToolApproval("a1", Request("a1", requestedAt: t0.AddMinutes(2)), ToolApprovalDecision.Approve("ops")), ct);

        var a1 = await store.GetAsync("a1", ct);
        Assert.That(a1, Is.Not.Null);
        Assert.That(a1!.Decision.Status, Is.EqualTo(ToolApprovalStatus.Approved), "Saving under an existing ID did not replace it.");
        Assert.That(a1.Decision.DecidedBy, Is.EqualTo("ops"));
        Assert.That(await store.GetAsync("missing", ct), Is.Null);

        var sessionOne = await store.ListBySessionAsync(Session, ct);
        Assert.That(sessionOne.Select(a => a.ApprovalId).ToList(), Is.EqualTo(new[] { "a2", "a1" }),
            "Approvals for a session are not ordered by request time, or the replaced record was duplicated.");

        var all = await ((IToolApprovalInbox)store).ListAllAsync(ct);
        Assert.That(all.Count, Is.EqualTo(3), "The inbox should hold one record per approval ID across all sessions.");
    }

    [Test]
    public async Task Evaluator_AStoredApprovedDecision_ShortCircuitsThePolicy()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var store = new InMemoryToolApprovalStore();
        var request = Request("appr-1");
        await store.SaveAsync(new PendingToolApproval("appr-1", request, ToolApprovalDecision.Approve("ops", "pre-approved")), ct);
        var policy = new CountingPolicy(ToolApprovalDecision.Reject("policy", "should not be consulted"));
        var audit = new RecordingAuditSink();

        var decision = await ToolApprovalEvaluator.EvaluateAsync(request, null, store, policy, null, audit, ct);

        Assert.That(decision.Status, Is.EqualTo(ToolApprovalStatus.Approved));
        Assert.That(decision.DecidedBy, Is.EqualTo("ops"));
        Assert.That(policy.Calls, Is.Zero, "The policy was asked even though a stored decision existed.");
        Assert.That(audit.Records.Single().GateType, Is.EqualTo("ToolApprovalStore"));
    }

    [Test]
    public async Task Evaluator_AStoredPendingDecision_IsNotHonoured()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var store = new InMemoryToolApprovalStore();
        var request = Request("appr-2");
        await store.SaveAsync(new PendingToolApproval("appr-2", request, ToolApprovalDecision.Pending()), ct);
        var policy = new CountingPolicy(ToolApprovalDecision.Approve("policy"));

        var decision = await ToolApprovalEvaluator.EvaluateAsync(request, null, store, policy, null, null, ct);

        Assert.That(policy.Calls, Is.EqualTo(1), "A stored pending record must not short-circuit the policy.");
        Assert.That(decision.DecidedBy, Is.EqualTo("policy"));
    }

    [Test]
    public async Task Evaluator_WithoutACallId_ReusesAStoredDecisionForTheSameToolAndArguments()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var store = new InMemoryToolApprovalStore();
        // The stored record has a different approval ID, so only the tool-and-arguments match can find it.
        await store.SaveAsync(new PendingToolApproval(
            "older-id",
            Request("older-id"),
            ToolApprovalDecision.Approve("ops", scope: ApprovalScope.SessionCall)), ct);

        var samePolicy = new CountingPolicy(ToolApprovalDecision.Reject("policy"));
        var same = await ToolApprovalEvaluator.EvaluateAsync(Request("new-id"), null, store, samePolicy, null, null, ct);

        Assert.That(same.Status, Is.EqualTo(ToolApprovalStatus.Approved), "The same tool and arguments did not reuse the stored decision.");
        Assert.That(samePolicy.Calls, Is.Zero);

        var differentPolicy = new CountingPolicy(ToolApprovalDecision.Reject("policy"));
        var different = await ToolApprovalEvaluator.EvaluateAsync(
            Request("third-id", args: """{"city":"Rome"}"""), null, store, differentPolicy, null, null, ct);

        Assert.That(different.Status, Is.EqualTo(ToolApprovalStatus.Rejected), "Different arguments reused another call's decision.");
        Assert.That(differentPolicy.Calls, Is.EqualTo(1));
    }

    [Test]
    public async Task Evaluator_WithACallId_DoesNotReuseAnotherCallsDecision()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var store = new InMemoryToolApprovalStore();
        await store.SaveAsync(new PendingToolApproval("older-id", Request("older-id"), ToolApprovalDecision.Approve("ops")), ct);
        var policy = new CountingPolicy(ToolApprovalDecision.Reject("policy"));

        var decision = await ToolApprovalEvaluator.EvaluateAsync(
            Request("call-9", callId: "call-9"), null, store, policy, null, null, ct);

        Assert.That(policy.Calls, Is.EqualTo(1), "A call with its own ID must be decided on its own, not by argument matching.");
        Assert.That(decision.Status, Is.EqualTo(ToolApprovalStatus.Rejected));
    }

    [Test]
    public async Task Evaluator_PersistsTheDecisionItMakes_AndRecordsTheGateInTheAudit()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var store = new InMemoryToolApprovalStore();
        var policy = new CountingPolicy(ToolApprovalDecision.Reject("policy", "not allowed"));
        var audit = new RecordingAuditSink();

        var decision = await ToolApprovalEvaluator.EvaluateAsync(Request("appr-3"), null, store, policy, null, audit, ct);

        Assert.That(decision.Status, Is.EqualTo(ToolApprovalStatus.Rejected));
        var saved = await store.GetAsync("appr-3", ct);
        Assert.That(saved, Is.Not.Null, "The decision was not written to the store.");
        Assert.That(saved!.Decision.Status, Is.EqualTo(ToolApprovalStatus.Rejected));
        Assert.That(saved.Decision.Reason, Is.EqualTo("not allowed"));

        var record = audit.Records.Single();
        Assert.That(record.ToolName, Is.EqualTo(Tool));
        Assert.That(record.GateType, Is.EqualTo(nameof(CountingPolicy)));
    }

    [Test]
    public void CreateApprovalId_IsStableForTheSameInputs_AndBindsACallId()
    {
        var first = ToolApprovalEvaluator.CreateApprovalId("s", "t", "{}");
        var second = ToolApprovalEvaluator.CreateApprovalId("s", "t", "{}");
        var otherArgs = ToolApprovalEvaluator.CreateApprovalId("s", "t", """{"x":1}""");
        var withCall = ToolApprovalEvaluator.CreateApprovalId("s", "t", "{}", "call-7");
        var sameCall = ToolApprovalEvaluator.CreateApprovalId("s", "t", "{}", "call-7");
        var otherCall = ToolApprovalEvaluator.CreateApprovalId("s", "t", "{}", "call-8");

        Assert.That(second, Is.EqualTo(first), "The same inputs produced different approval IDs.");
        Assert.That(first, Does.StartWith("approval-"));
        Assert.That(first.Length, Is.EqualTo("approval-".Length + 24));
        Assert.That(otherArgs, Is.Not.EqualTo(first), "Different arguments produced the same approval ID.");
        Assert.That(withCall, Is.Not.EqualTo("call-7"), "The call ID must be bound into an opaque approval ID.");
        Assert.That(withCall, Does.StartWith("approval-"));
        Assert.That(sameCall, Is.EqualTo(withCall));
        Assert.That(otherCall, Is.Not.EqualTo(withCall), "Different call IDs produced the same approval ID.");
    }

    [Test]
    public async Task Gate_AnExternalApproval_ResolvesAPendingToolCall()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var gate = new AsyncSignalApprovalGate(TimeSpan.FromSeconds(10));
        var store = new InMemoryToolApprovalStore();
        var policy = new CountingPolicy(ToolApprovalDecision.Pending("needs a person"));
        var asked = new TaskCompletionSource<ToolApprovalRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.OnApprovalRequested += (request, _) => asked.TrySetResult(request);

        var evaluation = ToolApprovalEvaluator
            .EvaluateAsync(Request("appr-gate"), null, store, policy, gate, null, ct)
            .AsTask();

        var seen = await asked.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.That(seen.ApprovalId, Is.EqualTo("appr-gate"));
        Assert.That(gate.PendingRequests.Select(r => r.ApprovalId), Does.Contain("appr-gate"));

        Assert.That(gate.TrySubmitDecision("appr-gate", ToolApprovalDecision.Approve("human", "looks fine")), Is.True,
            "The gate did not accept the external decision.");

        var decision = await evaluation.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.That(decision.Status, Is.EqualTo(ToolApprovalStatus.Approved));
        Assert.That(decision.DecidedBy, Is.EqualTo("human"));
        Assert.That(policy.Calls, Is.EqualTo(1));

        var saved = await store.GetAsync("appr-gate", ct);
        Assert.That(saved!.Decision.DecidedBy, Is.EqualTo("human"), "The gate's decision was not persisted.");
        Assert.That(gate.PendingRequests, Is.Empty, "A resolved request was left pending in the gate.");
    }

    [Test]
    public async Task Gate_WithNoAnswer_TimesOutAndKeepsThePendingDecision()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var gate = new AsyncSignalApprovalGate(TimeSpan.FromMilliseconds(50));

        var decision = await ToolApprovalEvaluator.EvaluateAsync(
            Request("appr-timeout"),
            null,
            null,
            new CountingPolicy(ToolApprovalDecision.Pending("waiting")),
            gate,
            null,
            ct);

        Assert.That(decision.Status, Is.EqualTo(ToolApprovalStatus.Pending),
            "A timed-out gate should return the pending decision, not approve or reject.");
        Assert.That(gate.PendingRequests, Is.Empty);
    }

    [Test]
    public async Task Agent_ADeniedCall_IsRecordedInTheStoreAndTheAuditUnderItsSession()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var calledWith = new List<string>();
        var tools = new ToolsFeature();
        Func<string, string> weather = city =>
        {
            calledWith.Add(city);
            return $"Sunny in {city}.";
        };
        tools.AddFunction(weather, Tool, "Gets the current weather for a city.", JsonSerializerOptions.Default);

        var store = new InMemoryToolApprovalStore();
        var audit = new RecordingAuditSink();
        var policy = new RuleBasedToolApprovalPolicy().DenyTool(Tool, "Denied by store test");
        var model = new ScriptedToolCallClient(_ => ScriptedToolCallClient.ToolCall(
            "call-1",
            Tool,
            new Dictionary<string, object?> { ["city"] = "Paris" }));
        var session = AgentTestKit.CreateSession(
            model,
            "agent-approval-session",
            [
                tools,
                new ServiceFeature<IToolApprovalPolicy>(policy),
                new ServiceFeature<IToolApprovalStore>(store),
                new ServiceFeature<IToolApprovalAuditSink>(audit),
            ]);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.InvokeAsync(AgentTestKit.UserMessage("What is the weather in Paris?"), ct).AsTask());

        Assert.That(calledWith, Is.Empty, "The denied tool ran.");
        var stored = await store.ListBySessionAsync("agent-approval-session", ct);
        Assert.That(stored.Count, Is.EqualTo(1), "The denied call was not recorded in the approval store.");
        Assert.That(stored[0].Request.ToolName, Is.EqualTo(Tool));
        Assert.That(stored[0].Decision.Status, Is.EqualTo(ToolApprovalStatus.Rejected));

        var audited = await audit.ListBySessionAsync("agent-approval-session", ct);
        Assert.That(audited.Count, Is.EqualTo(1), "The denied call was not written to the audit sink.");
        Assert.That(audited[0].ApprovalId, Is.EqualTo(stored[0].ApprovalId));
    }
}
