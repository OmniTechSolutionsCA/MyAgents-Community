using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;
using MyAgents.Runtime.Workers;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class DurableMidTurnCheckpointingTests
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private static JsonTypeInfo<T> GetTypeInfo<T>()
        => (JsonTypeInfo<T>)SerializerOptions.GetTypeInfo(typeof(T));

    [Test]
    public async Task ChatAgentRunHandler_exact_approval_resume_does_not_reexecute_earlier_round_tools()
    {
        var round1Calls = 0;
        var round2Calls = 0;
        string? capturedRound2Args = null;

        var chatClient = new ScriptedChatClient(
            // Round 0: model calls safe_step
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call-1", "safe_step", new Dictionary<string, object?> { ["value"] = "alpha" })])),
            // Round 1: model sees safe_step result and calls gated_step
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call-2", "gated_step", new Dictionary<string, object?> { ["target"] = "prod" })])),
            // Round 2 (after exact resume): model sees gated_step result and completes
            messages =>
            {
                var hasGatedResult = messages.Any(m =>
                    m.Contents.OfType<FunctionResultContent>().Any(fr => fr.CallId == "call-2"));
                Assert.That(hasGatedResult, Is.True, "Expected exact FunctionResultContent for call-2 on resume.");
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "All steps completed."));
            });

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddSingleton<IToolApprovalPolicy>(new GateNamedToolPolicy("gated_step"));
        services.AddMyAgentsChatRuntime();

        await using var provider = services.BuildServiceProvider();
        var sessionFactory = provider.GetRequiredService<IAgentSessionFactory>();

        var tools = new ToolsFeature()
            .AddFunction((string value) =>
            {
                round1Calls++;
                return $"safe:{value}";
            }, name: "safe_step", description: "Safe first step")
            .AddFunction((string target) =>
            {
                round2Calls++;
                capturedRound2Args = target;
                return $"deployed:{target}";
            }, name: "gated_step", description: "Approval-gated step");

        var definition = new AgentDefinition("durable-hitl-agent", [tools]);
        var handler = CreateHandler(sessionFactory, definition);

        var checkpoints = new List<string>();
        var inputJson = JsonSerializer.Serialize<IReadOnlyList<AgentMessage>>(
            [AgentMessage.FromText("user", "Run both steps")],
            GetTypeInfo<IReadOnlyList<AgentMessage>>());

        // Attempt 1: runs round 0 (safe_step), checkpoints, hits approval gate on round 1 (gated_step)
        var suspendContext = CreateRunContext("run-hitl-1", inputJson, checkpointJson: null, resumeInputJson: null, checkpoints);
        var suspendResult = await handler.ExecuteAsync(suspendContext);

        Assert.Multiple(() =>
        {
            Assert.That(suspendResult.Disposition, Is.EqualTo(AgentRunHandlerDisposition.WaitingForInput));
            Assert.That(round1Calls, Is.EqualTo(1));
            Assert.That(round2Calls, Is.EqualTo(0));
            Assert.That(suspendResult.CheckpointJson, Is.Not.Null);
        });

        var persistedCheckpoint = JsonSerializer.Deserialize(
            suspendResult.CheckpointJson!,
            GetTypeInfo<ChatAgentRunCheckpoint>());
        Assert.That(persistedCheckpoint?.TurnCheckpoint, Is.Not.Null);
        Assert.That(persistedCheckpoint!.TurnCheckpoint!.PendingToolCallId, Is.EqualTo("call-2"));

        // Attempt 2: resume with ApproveWithEdits (modified target = "staging")
        var decision = new ToolApprovalDecision(
            ToolApprovalStatus.Approved,
            DecidedAt: DateTimeOffset.UtcNow,
            Reason: "Use staging instead",
            DecidedBy: "reviewer",
            ModifiedArgumentsJson: """{"target":"staging"}""");
        var resumeJson = JsonSerializer.Serialize(decision, GetTypeInfo<ToolApprovalDecision>());

        var resumeContext = CreateRunContext(
            "run-hitl-1",
            inputJson,
            checkpointJson: suspendResult.CheckpointJson,
            resumeInputJson: resumeJson,
            checkpoints);
        var finalResult = await handler.ExecuteAsync(resumeContext);

        Assert.Multiple(() =>
        {
            Assert.That(finalResult.Disposition, Is.EqualTo(AgentRunHandlerDisposition.Completed));
            Assert.That(round1Calls, Is.EqualTo(1), "Round 1 side-effecting tool must NOT be re-executed on resume.");
            Assert.That(round2Calls, Is.EqualTo(1), "Approved tool must be executed directly once.");
            Assert.That(capturedRound2Args, Is.EqualTo("staging"), "ModifiedArgumentsJson must be applied.");
        });

        var turnResult = JsonSerializer.Deserialize(finalResult.OutputJson!, GetTypeInfo<AgentTurnResult>());
        Assert.That(turnResult?.Output[0].Content, Is.EqualTo("All steps completed."));
    }

    /// <summary>
    /// W2/D5: a suspended turn keeps its tool-call count in the checkpoint, and the approval call it executes on resume
    /// counts against the same budget, so a resume cannot buy a fresh allowance.
    /// </summary>
    [Test]
    public async Task Suspended_turn_resumes_with_its_budget_counters_and_the_approved_call_counts()
    {
        var safeCalls = 0;
        var gatedCalls = 0;
        var nextCalls = 0;

        var chatClient = new ScriptedChatClient(
            // Round 0: a normal tool.
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("budget-call-1", "safe_step", new Dictionary<string, object?>())])),
            // Round 1: the gated tool, which suspends the turn.
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("budget-call-2", "gated_step", new Dictionary<string, object?>())])),
            // Round 2 (after resume): one more tool than the remaining budget allows.
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("budget-call-3", "next_step", new Dictionary<string, object?>())])));

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddSingleton<IToolApprovalPolicy>(new GateNamedToolPolicy("gated_step"));
        services.AddMyAgentsChatRuntime(opts =>
        {
            opts.DefaultExecutionBudget = new ExecutionBudget(MaxToolCalls: 2);
        });

        await using var provider = services.BuildServiceProvider();
        var sessionFactory = provider.GetRequiredService<IAgentSessionFactory>();

        var tools = new ToolsFeature()
            .AddFunction(() => { safeCalls++; return "safe"; }, name: "safe_step", description: "Safe step")
            .AddFunction(() => { gatedCalls++; return "gated"; }, name: "gated_step", description: "Gated step")
            .AddFunction(() => { nextCalls++; return "next"; }, name: "next_step", description: "Next step");

        var handler = CreateHandler(sessionFactory, new AgentDefinition("budget-resume-agent", [tools]));
        var checkpoints = new List<string>();
        var inputJson = JsonSerializer.Serialize<IReadOnlyList<AgentMessage>>(
            [AgentMessage.FromText("user", "Run the steps")],
            GetTypeInfo<IReadOnlyList<AgentMessage>>());

        var suspended = await handler.ExecuteAsync(
            CreateRunContext("run-budget-1", inputJson, checkpointJson: null, resumeInputJson: null, checkpoints));
        Assert.That(suspended.Disposition, Is.EqualTo(AgentRunHandlerDisposition.WaitingForInput));

        var persisted = JsonSerializer.Deserialize(suspended.CheckpointJson!, GetTypeInfo<ChatAgentRunCheckpoint>());
        Assert.That(persisted!.TurnCheckpoint!.ToolCallCount, Is.EqualTo(1),
            "The executed tool call must be recorded in the checkpoint.");

        var decision = new ToolApprovalDecision(
            ToolApprovalStatus.Approved,
            DecidedAt: DateTimeOffset.UtcNow,
            DecidedBy: "reviewer");
        var resumeJson = JsonSerializer.Serialize(decision, GetTypeInfo<ToolApprovalDecision>());

        var exception = Assert.ThrowsAsync<ExecutionBudgetExceededException>(async () =>
            await handler.ExecuteAsync(CreateRunContext(
                "run-budget-1", inputJson, suspended.CheckpointJson, resumeJson, checkpoints)));

        Assert.Multiple(() =>
        {
            Assert.That(safeCalls, Is.EqualTo(1));
            Assert.That(gatedCalls, Is.EqualTo(1), "The approved call runs exactly once on resume.");
            Assert.That(nextCalls, Is.EqualTo(0), "The over-budget call must not execute.");
            Assert.That(exception!.Kind, Is.EqualTo(ExecutionBudgetKind.ToolCalls));
            Assert.That(exception.Observed, Is.EqualTo(3),
                "1 call before suspension + 1 approved call + 1 attempted call exceeds the budget of 2.");
        });
    }

    [Test]
    public async Task ChatAgentRunHandler_exact_rejection_resume_feeds_structured_rejection_to_model()
    {
        var gatedCalls = 0;
        string? observedRejectionPayload = null;

        var chatClient = new ScriptedChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call-reject-1", "delete_all", new Dictionary<string, object?>())])),
            messages =>
            {
                var resultContent = messages
                    .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
                    .FirstOrDefault(fr => fr.CallId == "call-reject-1");
                observedRejectionPayload = resultContent?.Result?.ToString();
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Understood, skipping deletion."));
            });

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddSingleton<IToolApprovalPolicy>(new RequireApprovalPolicy());
        services.AddMyAgentsChatRuntime();

        await using var provider = services.BuildServiceProvider();
        var sessionFactory = provider.GetRequiredService<IAgentSessionFactory>();

        var tools = new ToolsFeature()
            .AddFunction(() =>
            {
                gatedCalls++;
                return "deleted";
            }, name: "delete_all", description: "Destructive tool");

        var handler = CreateHandler(sessionFactory, new AgentDefinition("reject-agent", [tools]));
        var inputJson = JsonSerializer.Serialize<IReadOnlyList<AgentMessage>>(
            [AgentMessage.FromText("user", "Delete everything")],
            GetTypeInfo<IReadOnlyList<AgentMessage>>());

        var checkpoints = new List<string>();
        var suspendResult = await handler.ExecuteAsync(CreateRunContext("run-reject-1", inputJson, null, null, checkpoints));
        Assert.That(suspendResult.Disposition, Is.EqualTo(AgentRunHandlerDisposition.WaitingForInput));

        var rejection = new ToolApprovalDecision(
            ToolApprovalStatus.Rejected,
            DecidedAt: DateTimeOffset.UtcNow,
            Reason: "Too risky",
            DecidedBy: "admin");
        var resumeResult = await handler.ExecuteAsync(CreateRunContext(
            "run-reject-1",
            inputJson,
            suspendResult.CheckpointJson,
            JsonSerializer.Serialize(rejection, GetTypeInfo<ToolApprovalDecision>()),
            checkpoints));

        Assert.Multiple(() =>
        {
            Assert.That(resumeResult.Disposition, Is.EqualTo(AgentRunHandlerDisposition.Completed));
            Assert.That(gatedCalls, Is.EqualTo(0));
            Assert.That(observedRejectionPayload, Does.Contain("approval_rejected"));
            Assert.That(observedRejectionPayload, Does.Contain("Too risky"));
        });
    }

    [Test]
    public async Task ChatAgentRunHandler_crash_recovery_resumes_from_last_committed_round()
    {
        var round1Calls = 0;
        var modelCalls = 0;

        var chatClient = new ScriptedChatClient(
            // Worker 1, round 0: calls step_one
            _ =>
            {
                modelCalls++;
                return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("call-crash-1", "step_one", new Dictionary<string, object?>())]));
            },
            // Worker 1, round 1: simulate worker crash / transient failure
            _ =>
            {
                modelCalls++;
                throw new InvalidOperationException("Simulated worker crash after round 1 checkpoint.");
            },
            // Worker 2, resumes at round 1 with step_one result already in transcript
            messages =>
            {
                modelCalls++;
                var hasStepOne = messages.Any(m =>
                    m.Contents.OfType<FunctionResultContent>().Any(fr => fr.CallId == "call-crash-1"));
                Assert.That(hasStepOne, Is.True, "Resumed worker must see round 0's tool result in transcript.");
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Recovered cleanly."));
            });

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddMyAgentsChatRuntime();

        await using var provider = services.BuildServiceProvider();
        var sessionFactory = provider.GetRequiredService<IAgentSessionFactory>();

        var tools = new ToolsFeature()
            .AddFunction(() =>
            {
                round1Calls++;
                return "step-one-done";
            }, name: "step_one", description: "Side-effecting step 1");

        var handler = CreateHandler(sessionFactory, new AgentDefinition("crash-agent", [tools]));
        var inputJson = JsonSerializer.Serialize<IReadOnlyList<AgentMessage>>(
            [AgentMessage.FromText("user", "Run durable task")],
            GetTypeInfo<IReadOnlyList<AgentMessage>>());

        var checkpoints = new List<string>();

        // Worker 1 crashes after round 0's checkpoint is saved
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await handler.ExecuteAsync(CreateRunContext("run-crash-1", inputJson, null, null, checkpoints)));

        Assert.Multiple(() =>
        {
            Assert.That(round1Calls, Is.EqualTo(1));
            // RFC 0013 writes twice per tool round: the tool-call journal before the tools run, then the round boundary.
            // What matters here is that the round was committed and that the journal travelled with it.
            Assert.That(checkpoints, Is.Not.Empty, "Expected a committed checkpoint after round 0.");
            Assert.That(checkpoints[^1], Does.Contain("\"completedRounds\":1"),
                "The last committed checkpoint is the round boundary, not only the intent flush.");
            Assert.That(checkpoints[^1], Does.Contain("journal"),
                "The committed checkpoint carries the tool-call journal.");
        });

        // Worker 2 claims the run with the last committed checkpoint and no resume input
        var recoveryResult = await handler.ExecuteAsync(
            CreateRunContext("run-crash-1", inputJson, checkpoints[^1], resumeInputJson: null, checkpoints));

        Assert.Multiple(() =>
        {
            Assert.That(recoveryResult.Disposition, Is.EqualTo(AgentRunHandlerDisposition.Completed));
            Assert.That(round1Calls, Is.EqualTo(1), "step_one must NOT be re-executed after crash recovery.");
            Assert.That(modelCalls, Is.EqualTo(3));
        });

        var turnResult = JsonSerializer.Deserialize(recoveryResult.OutputJson!, GetTypeInfo<AgentTurnResult>());
        Assert.That(turnResult?.Output[0].Content, Is.EqualTo("Recovered cleanly."));
    }

    [Test]
    public async Task ChatAgentRunHandler_multi_call_batch_preserves_prior_results_and_executes_trailing_calls_on_resume()
    {
        var safe1Calls = 0;
        var gated2Calls = 0;
        var safe3Calls = 0;

        var chatClient = new ScriptedChatClient(
            // Single assistant message emitting 3 tool calls: safe_1, gated_2, safe_3
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("batch-1", "safe_1", new Dictionary<string, object?>()),
                new FunctionCallContent("batch-2", "gated_2", new Dictionary<string, object?>()),
                new FunctionCallContent("batch-3", "safe_3", new Dictionary<string, object?>())
            ])),
            // Next model call after resume must see all 3 FunctionResultContent items
            messages =>
            {
                var resultIds = messages
                    .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
                    .Select(fr => fr.CallId)
                    .ToHashSet(StringComparer.Ordinal);
                Assert.Multiple(() =>
                {
                    Assert.That(resultIds, Does.Contain("batch-1"));
                    Assert.That(resultIds, Does.Contain("batch-2"));
                    Assert.That(resultIds, Does.Contain("batch-3"));
                });
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "All three batch calls answered."));
            });

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddSingleton<IToolApprovalPolicy>(new GateNamedToolPolicy("gated_2"));
        services.AddMyAgentsChatRuntime();

        await using var provider = services.BuildServiceProvider();
        var sessionFactory = provider.GetRequiredService<IAgentSessionFactory>();

        var tools = new ToolsFeature()
            .AddFunction(() => { safe1Calls++; return "r1"; }, name: "safe_1", description: "First call")
            .AddFunction(() => { gated2Calls++; return "r2"; }, name: "gated_2", description: "Gated middle call")
            .AddFunction(() => { safe3Calls++; return "r3"; }, name: "safe_3", description: "Trailing call");

        var handler = CreateHandler(sessionFactory, new AgentDefinition("batch-hitl-agent", [tools]));
        var inputJson = JsonSerializer.Serialize<IReadOnlyList<AgentMessage>>(
            [AgentMessage.FromText("user", "Run all three calls")],
            GetTypeInfo<IReadOnlyList<AgentMessage>>());

        var checkpoints = new List<string>();
        var suspendResult = await handler.ExecuteAsync(CreateRunContext("run-batch-1", inputJson, null, null, checkpoints));

        Assert.Multiple(() =>
        {
            Assert.That(suspendResult.Disposition, Is.EqualTo(AgentRunHandlerDisposition.WaitingForInput));
            Assert.That(safe1Calls, Is.EqualTo(1), "safe_1 should have run before gated_2 suspended.");
            Assert.That(gated2Calls, Is.EqualTo(0));
            Assert.That(safe3Calls, Is.EqualTo(0));
        });

        var approval = new ToolApprovalDecision(
            ToolApprovalStatus.Approved,
            DecidedAt: DateTimeOffset.UtcNow,
            DecidedBy: "reviewer");
        var resumeResult = await handler.ExecuteAsync(CreateRunContext(
            "run-batch-1",
            inputJson,
            suspendResult.CheckpointJson,
            JsonSerializer.Serialize(approval, GetTypeInfo<ToolApprovalDecision>()),
            checkpoints));

        Assert.Multiple(() =>
        {
            Assert.That(resumeResult.Disposition, Is.EqualTo(AgentRunHandlerDisposition.Completed));
            Assert.That(safe1Calls, Is.EqualTo(1), "safe_1 must not re-run on resume.");
            Assert.That(gated2Calls, Is.EqualTo(1), "gated_2 must execute on resume.");
            Assert.That(safe3Calls, Is.EqualTo(1), "safe_3 must execute after gated_2 on resume.");
        });

        var turnResult = JsonSerializer.Deserialize(resumeResult.OutputJson!, GetTypeInfo<AgentTurnResult>());
        Assert.That(turnResult?.Output[0].Content, Is.EqualTo("All three batch calls answered."));
    }

    [Test]
    public async Task ChatAgentRunHandler_ungated_durable_batch_executes_tools_in_parallel()
    {
        var entered = 0;
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var chatClient = new ScriptedChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("par-1", "parallel_a", new Dictionary<string, object?>()),
                new FunctionCallContent("par-2", "parallel_b", new Dictionary<string, object?>())
            ])),
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Parallel done.")));

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddMyAgentsChatRuntime();

        await using var provider = services.BuildServiceProvider();
        var sessionFactory = provider.GetRequiredService<IAgentSessionFactory>();

        async Task<string> BarrierToolAsync(string label, CancellationToken ct)
        {
            if (Interlocked.Increment(ref entered) == 2)
                bothEntered.TrySetResult();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
            await bothEntered.Task.WaitAsync(timeoutCts.Token);
            return label;
        }

        var tools = new ToolsFeature()
            .AddFunction((CancellationToken ct) => BarrierToolAsync("a", ct), name: "parallel_a", description: "Parallel tool A")
            .AddFunction((CancellationToken ct) => BarrierToolAsync("b", ct), name: "parallel_b", description: "Parallel tool B");

        var handler = CreateHandler(sessionFactory, new AgentDefinition("parallel-durable-agent", [tools]));
        var inputJson = JsonSerializer.Serialize<IReadOnlyList<AgentMessage>>(
            [AgentMessage.FromText("user", "Run in parallel")],
            GetTypeInfo<IReadOnlyList<AgentMessage>>());

        var checkpoints = new List<string>();
        var result = await handler.ExecuteAsync(CreateRunContext("run-par-1", inputJson, null, null, checkpoints));

        Assert.That(result.Disposition, Is.EqualTo(AgentRunHandlerDisposition.Completed));
        Assert.That(bothEntered.Task.IsCompletedSuccessfully, Is.True, "Both tools should execute concurrently.");
    }

    [Test]
    public async Task ChatAgentRunHandler_chained_approvals_in_single_batch_resume_in_order()
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["s1"] = 0, ["g2"] = 0, ["s3"] = 0, ["g4"] = 0, ["s5"] = 0
        };

        var chatClient = new ScriptedChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("c1", "s1", new Dictionary<string, object?>()),
                new FunctionCallContent("c2", "g2", new Dictionary<string, object?>()),
                new FunctionCallContent("c3", "s3", new Dictionary<string, object?>()),
                new FunctionCallContent("c4", "g4", new Dictionary<string, object?>()),
                new FunctionCallContent("c5", "s5", new Dictionary<string, object?>())
            ])),
            messages =>
            {
                var ids = messages
                    .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
                    .Select(fr => fr.CallId)
                    .ToArray();
                Assert.That(ids, Is.EqualTo(new[] { "c1", "c2", "c3", "c4", "c5" }));
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "All five completed."));
            });

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddSingleton<IToolApprovalPolicy>(new GateNamedToolsPolicy("g2", "g4"));
        services.AddMyAgentsChatRuntime();

        await using var provider = services.BuildServiceProvider();
        var sessionFactory = provider.GetRequiredService<IAgentSessionFactory>();

        var tools = new ToolsFeature()
            .AddFunction(() => { counts["s1"]++; return "r1"; }, name: "s1", description: "Step 1")
            .AddFunction(() => { counts["g2"]++; return "r2"; }, name: "g2", description: "Gated 2")
            .AddFunction(() => { counts["s3"]++; return "r3"; }, name: "s3", description: "Step 3")
            .AddFunction(() => { counts["g4"]++; return "r4"; }, name: "g4", description: "Gated 4")
            .AddFunction(() => { counts["s5"]++; return "r5"; }, name: "s5", description: "Step 5");

        var handler = CreateHandler(sessionFactory, new AgentDefinition("chained-batch-agent", [tools]));
        var inputJson = JsonSerializer.Serialize<IReadOnlyList<AgentMessage>>(
            [AgentMessage.FromText("user", "Run all 5")],
            GetTypeInfo<IReadOnlyList<AgentMessage>>());
        var approveJson = JsonSerializer.Serialize(
            new ToolApprovalDecision(ToolApprovalStatus.Approved, DateTimeOffset.UtcNow, DecidedBy: "reviewer"),
            GetTypeInfo<ToolApprovalDecision>());

        var checkpoints = new List<string>();

        // Suspend 1: s1 ran, g2 pending
        var s1 = await handler.ExecuteAsync(CreateRunContext("run-chain-1", inputJson, null, null, checkpoints));
        Assert.That(s1.Disposition, Is.EqualTo(AgentRunHandlerDisposition.WaitingForInput));
        Assert.That(counts["s1"], Is.EqualTo(1));
        Assert.That(counts["g2"], Is.EqualTo(0));

        // Suspend 2: g2 approved & ran, s3 ran, g4 pending
        var s2 = await handler.ExecuteAsync(CreateRunContext("run-chain-1", inputJson, s1.CheckpointJson, approveJson, checkpoints));
        Assert.That(s2.Disposition, Is.EqualTo(AgentRunHandlerDisposition.WaitingForInput));
        Assert.That(counts["s1"], Is.EqualTo(1));
        Assert.That(counts["g2"], Is.EqualTo(1));
        Assert.That(counts["s3"], Is.EqualTo(1));
        Assert.That(counts["g4"], Is.EqualTo(0));

        // Final resume: g4 approved & ran, s5 ran, completes
        var finalResult = await handler.ExecuteAsync(CreateRunContext("run-chain-1", inputJson, s2.CheckpointJson, approveJson, checkpoints));
        Assert.Multiple(() =>
        {
            Assert.That(finalResult.Disposition, Is.EqualTo(AgentRunHandlerDisposition.Completed));
            Assert.That(counts["s1"], Is.EqualTo(1));
            Assert.That(counts["g2"], Is.EqualTo(1));
            Assert.That(counts["s3"], Is.EqualTo(1));
            Assert.That(counts["g4"], Is.EqualTo(1));
            Assert.That(counts["s5"], Is.EqualTo(1));
        });
    }

    [Test]
    public async Task InvokeStreamingAsync_checkpoints_on_suspend_and_resumes_exact_approval_without_reexecuting_round_0()
    {
        var round0Calls = 0;
        var gatedCalls = 0;

        var chatClient = new ScriptedChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("sc-1", "safe_stream_step", new Dictionary<string, object?>())])),
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("sc-2", "gated_stream_step", new Dictionary<string, object?>())])),
            messages =>
            {
                var ids = messages
                    .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
                    .Select(fr => fr.CallId)
                    .ToArray();
                Assert.That(ids, Is.EqualTo(new[] { "sc-1", "sc-2" }));
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Stream resumed and finished."));
            });

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddSingleton<IToolApprovalPolicy>(new GateNamedToolPolicy("gated_stream_step"));
        services.AddMyAgentsChatRuntime();

        await using var provider = services.BuildServiceProvider();
        var sessionFactory = provider.GetRequiredService<IAgentSessionFactory>();

        var tools = new ToolsFeature()
            .AddFunction(() => { round0Calls++; return "s0"; }, name: "safe_stream_step", description: "Safe step")
            .AddFunction(() => { gatedCalls++; return "s1"; }, name: "gated_stream_step", description: "Gated step");

        var definition = new AgentDefinition("stream-durable-agent", [tools]);
        var sink = new CapturingCheckpointSink();

        await using var session = sessionFactory.CreateSession("stream-session-1", definition);

        // Attempt 1: streams until gated_stream_step suspends
        Assert.ThrowsAsync<ToolApprovalRequiredException>(async () =>
        {
            await foreach (var _ in session.InvokeStreamingAsync(
                [AgentMessage.FromText("user", "Run streaming steps")],
                ctx => ctx.Capabilities.Set<ITurnCheckpointSink>(sink)))
            {
            }
        });

        Assert.Multiple(() =>
        {
            Assert.That(round0Calls, Is.EqualTo(1));
            Assert.That(gatedCalls, Is.EqualTo(0));
            Assert.That(sink.LastCheckpoint?.PendingToolCallId, Is.EqualTo("sc-2"));
        });

        // Attempt 2: resume streaming with approval decision
        var decision = new ToolApprovalDecision(ToolApprovalStatus.Approved, DateTimeOffset.UtcNow, DecidedBy: "reviewer");
        var chunks = new List<string>();
        await foreach (var chunk in session.InvokeStreamingAsync(
            [AgentMessage.FromText("user", "Run streaming steps")],
            ctx =>
            {
                ctx.Capabilities.Set<ITurnCheckpointSink>(sink);
                ctx.Capabilities.Set(new TurnResumeState(sink.LastCheckpoint!, decision));
            }))
        {
            chunks.AddRange(chunk.Output.Select(m => m.Content));
        }

        Assert.Multiple(() =>
        {
            Assert.That(round0Calls, Is.EqualTo(1), "Round 0 tool must not re-run on streaming resume.");
            Assert.That(gatedCalls, Is.EqualTo(1));
            Assert.That(string.Concat(chunks), Is.EqualTo("Stream resumed and finished."));
        });
    }

    [Test]
    public async Task ChatAgentRunHandler_preserves_multimodal_IContentTool_parts_across_checkpoint_resume()
    {
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        IReadOnlyList<AIContent>? resumedParts = null;

        var chatClient = new ScriptedChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("mm-1", "capture_screenshot", new Dictionary<string, object?>())])),
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("mm-2", "gated_publish", new Dictionary<string, object?>())])),
            messages =>
            {
                var mmResult = messages
                    .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
                    .FirstOrDefault(fr => fr.CallId == "mm-1");
                resumedParts = mmResult?.Result as IReadOnlyList<AIContent>;
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Published screenshot."));
            });

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddSingleton<IToolApprovalPolicy>(new GateNamedToolPolicy("gated_publish"));
        services.AddMyAgentsChatRuntime();

        await using var provider = services.BuildServiceProvider();
        var sessionFactory = provider.GetRequiredService<IAgentSessionFactory>();

        var tools = new ToolsFeature()
            .Add(new MultimodalStubTool("capture_screenshot",
            [
                new TextAgentContent("Screenshot captured"),
                new ImageAgentContent(pngBytes, "image/png")
            ]))
            .AddFunction(() => "published", name: "gated_publish", description: "Publish");

        var handler = CreateHandler(sessionFactory, new AgentDefinition("mm-agent", [tools]));
        var inputJson = JsonSerializer.Serialize<IReadOnlyList<AgentMessage>>(
            [AgentMessage.FromText("user", "Capture and publish")],
            GetTypeInfo<IReadOnlyList<AgentMessage>>());
        var approveJson = JsonSerializer.Serialize(
            new ToolApprovalDecision(ToolApprovalStatus.Approved, DateTimeOffset.UtcNow, DecidedBy: "reviewer"),
            GetTypeInfo<ToolApprovalDecision>());

        var checkpoints = new List<string>();
        var suspended = await handler.ExecuteAsync(CreateRunContext("run-mm-1", inputJson, null, null, checkpoints));
        Assert.That(suspended.Disposition, Is.EqualTo(AgentRunHandlerDisposition.WaitingForInput));

        var completed = await handler.ExecuteAsync(CreateRunContext("run-mm-1", inputJson, suspended.CheckpointJson, approveJson, checkpoints));
        Assert.Multiple(() =>
        {
            Assert.That(completed.Disposition, Is.EqualTo(AgentRunHandlerDisposition.Completed));
            Assert.That(resumedParts, Is.Not.Null);
            Assert.That(resumedParts!, Has.Count.EqualTo(2));
            Assert.That(resumedParts![0], Is.InstanceOf<TextContent>());
            Assert.That(((TextContent)resumedParts![0]).Text, Is.EqualTo("Screenshot captured"));
            Assert.That(resumedParts![1], Is.InstanceOf<DataContent>());
            var data = (DataContent)resumedParts![1];
            Assert.That(data.MediaType, Is.EqualTo("image/png"));
            Assert.That(data.Data.ToArray(), Is.EqualTo(pngBytes));
        });
    }

    private sealed class MultimodalStubTool(string name, IReadOnlyList<AgentContent> parts) : IContentTool
    {
        public string Name => name;
        public string Description => "Multimodal test tool";
        public string InputSchemaJson => "{}";

        public ValueTask<string> InvokeAsync(string argumentsJson, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ToolContentText.Summarize(parts));

        public ValueTask<IReadOnlyList<AgentContent>> InvokeContentAsync(string argumentsJson, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(parts);
    }

    private sealed class CapturingCheckpointSink : ITurnCheckpointSink
    {
        public AgentTurnCheckpoint? LastCheckpoint { get; private set; }

        public ValueTask SaveAsync(AgentTurnCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            LastCheckpoint = checkpoint;
            return ValueTask.CompletedTask;
        }
    }

    // #103: the durable worker path. A checkpoint persisted by a newer node (here: a higher payload version and a member
    // this build does not define) must not be resumed with that member silently dropped.
    [Test]
    public async Task ChatAgentRunHandler_refuses_a_checkpoint_written_with_a_newer_payload_version()
    {
        var stepCalls = 0;
        var modelCalls = 0;
        var chatClient = new ScriptedChatClient(
            _ =>
            {
                modelCalls++;
                return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("call-v-1", "step_one", new Dictionary<string, object?>())]));
            },
            _ =>
            {
                modelCalls++;
                throw new InvalidOperationException("Simulated worker crash after round 1 checkpoint.");
            });

        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(chatClient);
        services.AddMyAgentsChatRuntime();
        await using var provider = services.BuildServiceProvider();

        var tools = new ToolsFeature()
            .AddFunction(() =>
            {
                stepCalls++;
                return "step-one-done";
            }, name: "step_one", description: "Side-effecting step 1");
        var handler = CreateHandler(
            provider.GetRequiredService<IAgentSessionFactory>(), new AgentDefinition("version-agent", [tools]));
        var inputJson = JsonSerializer.Serialize<IReadOnlyList<AgentMessage>>(
            [AgentMessage.FromText("user", "Run durable task")],
            GetTypeInfo<IReadOnlyList<AgentMessage>>());

        // A real committed checkpoint, written by this build.
        var checkpoints = new List<string>();
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await handler.ExecuteAsync(CreateRunContext("run-version-1", inputJson, null, null, checkpoints)));
        var committed = checkpoints[^1];
        Assert.That(committed, Does.Contain("\"version\":2"), "the committed checkpoint carries the journal (version 2)");

        // The same checkpoint as a newer node would have written it.
        var fromNewerNode = committed
            .Replace("\"version\":2", "\"version\":3", StringComparison.Ordinal)
            .Replace("\"completedRounds\":", "\"stateFromTheFuture\":\"x\",\"completedRounds\":", StringComparison.Ordinal);
        var modelCallsBeforeResume = modelCalls;

        var exception = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await handler.ExecuteAsync(CreateRunContext("run-version-1", inputJson, fromNewerNode, null, checkpoints)));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Message, Does.Contain("payload version 3"));
            Assert.That(modelCalls, Is.EqualTo(modelCallsBeforeResume), "the model is not asked on a refused resume");
            Assert.That(stepCalls, Is.EqualTo(1), "no tool runs again on a refused resume");
        });
    }

    private static ChatAgentRunHandler CreateHandler(IAgentSessionFactory factory, AgentDefinition definition)
        => new(
            "chat-durable-test",
            factory,
            definition,
            GetTypeInfo<IReadOnlyList<AgentMessage>>(),
            GetTypeInfo<ChatAgentRunCheckpoint>(),
            GetTypeInfo<ToolApprovalDecision>(),
            GetTypeInfo<AgentTurnResult>());

    private static AgentRunContext CreateRunContext(
        string runId,
        string inputJson,
        string? checkpointJson,
        string? resumeInputJson,
        List<string> savedCheckpoints)
    {
        var request = new AgentRunRequest("chat-durable-test", inputJson, "test-scope");
        var lease = new AgentRunLease(
            runId,
            request,
            "lease-1",
            "worker-1",
            FencingToken: 1,
            Attempt: 1,
            3,
            LeaseExpiresAt: DateTimeOffset.UtcNow.AddMinutes(5),
            CheckpointJson: checkpointJson,
            ResumeInputJson: resumeInputJson);

        return new AgentRunContext(lease, (json, _) =>
        {
            savedCheckpoints.Add(json);
            return ValueTask.FromResult(true);
        });
    }

    private sealed class GateNamedToolPolicy(string gatedToolName) : IToolApprovalPolicy
    {
        public ValueTask<ToolApprovalDecision> DecideAsync(
            ToolApprovalRequest request,
            CancellationToken cancellationToken = default)
        {
            var status = string.Equals(request.ToolName, gatedToolName, StringComparison.OrdinalIgnoreCase)
                ? ToolApprovalStatus.Pending
                : ToolApprovalStatus.Approved;
            return ValueTask.FromResult(new ToolApprovalDecision(status, DateTimeOffset.UtcNow));
        }
    }

    private sealed class GateNamedToolsPolicy(params string[] gatedToolNames) : IToolApprovalPolicy
    {
        private readonly HashSet<string> _gated = new(gatedToolNames, StringComparer.OrdinalIgnoreCase);

        public ValueTask<ToolApprovalDecision> DecideAsync(
            ToolApprovalRequest request,
            CancellationToken cancellationToken = default)
        {
            var status = _gated.Contains(request.ToolName)
                ? ToolApprovalStatus.Pending
                : ToolApprovalStatus.Approved;
            return ValueTask.FromResult(new ToolApprovalDecision(status, DateTimeOffset.UtcNow));
        }
    }

    private sealed class ScriptedChatClient(params Func<IEnumerable<ChatMessage>, ChatResponse>[] handlers) : IChatClient
    {
        private int _index;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (_index >= handlers.Length)
                throw new InvalidOperationException($"Unexpected chat call #{_index + 1}.");
            return Task.FromResult(handlers[_index++](messages));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var message in response.Messages)
            {
                yield return new ChatResponseUpdate(message.Role, message.Contents);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
