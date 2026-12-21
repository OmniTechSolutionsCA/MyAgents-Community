using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Environments;
using MyAgents.Core.Execution;
using MyAgents.Core.Tools;
using MyAgents.Core.Workflows;
using MyAgents.Runtime.Chat;
using MyAgents.Runtime.Workers;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class ExecutionEnvironmentIntegrationTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private static JsonTypeInfo<T> TypeInfo<T>() => (JsonTypeInfo<T>)JsonOptions.GetTypeInfo(typeof(T));

    private static ExecutionEnvironmentOptions Options(FakeExecutionEnvironmentProvider provider, Action<ExecutionEnvironmentOptions>? configure = null)
    {
        var options = new ExecutionEnvironmentOptions
        {
            Spec = new EnvironmentSpec(provider.ProviderId, "test-template"),
        };
        configure?.Invoke(options);
        return options;
    }

    private static ExecutionEnvironmentCoordinator Coordinator(
        InMemoryExecutionEnvironmentStore store,
        FakeExecutionEnvironmentProvider provider,
        ExecutionEnvironmentOptions options)
        => new(store, new[] { provider }, Microsoft.Extensions.Options.Options.Create(options));

    private static AgentRunLease Lease(
        string runId,
        long fencingToken = 1,
        string handlerId = "chat-env",
        string inputJson = "{}",
        string? checkpointJson = null,
        string? resumeInputJson = null,
        string? scopeKey = "scope-1")
        => new(
            runId,
            new AgentRunRequest(handlerId, inputJson, ScopeKey: scopeKey),
            "worker-1",
            $"lease-{fencingToken}",
            fencingToken,
            1,
            0,
            DateTimeOffset.UtcNow.AddMinutes(5),
            checkpointJson,
            resumeInputJson);

    private static IEnvironmentRuntimeSession Session(
        ExecutionEnvironmentCoordinator coordinator,
        AgentRunLease lease)
        => (IEnvironmentRuntimeSession)coordinator.CreateEnvironment(lease);

    private static ChatAgentRunHandler ChatHandler(
        IAgentSessionFactory factory,
        AgentDefinition definition,
        string handlerId = "chat-env-test")
        => new(
            handlerId,
            factory,
            definition,
            TypeInfo<IReadOnlyList<AgentMessage>>(),
            TypeInfo<ChatAgentRunCheckpoint>(),
            TypeInfo<ToolApprovalDecision>(),
            TypeInfo<AgentTurnResult>());

    private static string MessagesJson(string text)
        => JsonSerializer.Serialize<IReadOnlyList<AgentMessage>>(
            [AgentMessage.FromText("user", text)],
            TypeInfo<IReadOnlyList<AgentMessage>>());

    private static ChatResponse CallResponse(string callId, string tool, object? arguments = null)
        => new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, tool, arguments is null ? new Dictionary<string, object?>() : JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments)))]));

    private static string ApprovalJson()
        => JsonSerializer.Serialize(
            new ToolApprovalDecision(ToolApprovalStatus.Approved, DateTimeOffset.UtcNow, DecidedBy: "reviewer"),
            TypeInfo<ToolApprovalDecision>());

    private static IAgentSessionFactory ChatFactory(IChatClient chatClient, IToolApprovalPolicy? policy = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(chatClient);
        if (policy is not null)
            services.AddSingleton(policy);
        services.AddMyAgentsChatRuntime();
        return services.BuildServiceProvider().GetRequiredService<IAgentSessionFactory>();
    }

    // ------------------------------------------------------------------------------------------------------------
    // End-to-end Chat runtime + RFC 0013 journal + RFC 0019 capture/restore
    // ------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task EveryRound_interrupted_round_replays_and_restores_last_committed_capture()
    {
        var environmentProvider = new FakeExecutionEnvironmentProvider();
        var store = new InMemoryExecutionEnvironmentStore();
        var options = Options(environmentProvider, static o => o.CapturePolicy = EnvironmentCapturePolicy.EveryRound);
        var coordinator = Coordinator(store, environmentProvider, options);

        string? handle = null;
        var mutateOneCalls = 0;
        var mutateTwoCalls = 0;
        var seenBeforeMutateTwo = new List<string>();
        var chatClient = new ScriptedChatClient(
            _ => CallResponse("call-m1", "mutate_one", new { state = "v1" }),
            _ => CallResponse("call-m2", "mutate_two", new { state = "v2" }),
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Recovered.")));

        await using var services = new ServiceCollection()
            .AddSingleton<IChatClient>(chatClient)
            .AddMyAgentsChatRuntime()
            .BuildServiceProvider();
        var tools = new ToolsFeature()
            .Add(new AsyncTool("mutate_one", async (arguments, ct) =>
            {
                var state = JsonDocument.Parse(arguments).RootElement.GetProperty("state").GetString()!;
                var environment = ExecutionEnvironmentContext.Current!;
                handle = await environment.GetHandleAsync(ct);
                environmentProvider.SetState(handle, state);
                mutateOneCalls++;
                return "one";
            }))
            .Add(new AsyncTool("mutate_two", async (arguments, ct) =>
            {
                var state = JsonDocument.Parse(arguments).RootElement.GetProperty("state").GetString()!;
                var environment = ExecutionEnvironmentContext.Current!;
                handle = await environment.GetHandleAsync(ct);
                seenBeforeMutateTwo.Add(environmentProvider.GetState(handle));
                environmentProvider.SetState(handle, mutateTwoCalls == 0 ? "uncommitted" : "replayed");
                mutateTwoCalls++;
                return state;
            }));
        var handler = ChatHandler(
            services.GetRequiredService<IAgentSessionFactory>(),
            new AgentDefinition("every-round-agent", [tools]));
        var inputJson = MessagesJson("Run both mutations");

        var checkpoints = new List<string>();
        var crashOnRoundTwoCommit = true;
        AgentRunContext CreateContext(string runId, long token, string? checkpointJson)
            => new(Lease(runId, token, inputJson: inputJson, checkpointJson: checkpointJson), async (json, _) =>
            {
                var checkpoint = JsonSerializer.Deserialize<ChatAgentRunCheckpoint>(json, TypeInfo<ChatAgentRunCheckpoint>());
                if (crashOnRoundTwoCommit &&
                    checkpoint?.TurnCheckpoint is { Boundary: AgentTurnCheckpointBoundary.RoundCompleted, CompletedRounds: 2 })
                {
                    crashOnRoundTwoCommit = false;
                    throw new InvalidOperationException("Simulated worker crash before the second round checkpoint committed.");
                }
                checkpoints.Add(json);
                await Task.CompletedTask;
                return true;
            });

        using (var first = Session(coordinator, Lease("run-every-round", 1)))
        {
            using var scope = ExecutionEnvironmentContext.Push(first);
            Assert.CatchAsync<InvalidOperationException>(async () =>
                await handler.ExecuteAsync(CreateContext("run-every-round", 1, null)));
        }

        Assert.Multiple(() =>
        {
            Assert.That(mutateOneCalls, Is.EqualTo(1));
            Assert.That(mutateTwoCalls, Is.EqualTo(1));
            Assert.That(handle, Is.Not.Null);
            Assert.That(environmentProvider.GetState(handle!), Is.EqualTo("uncommitted"));
        });
        var lastCommitted = JsonSerializer.Deserialize<ChatAgentRunCheckpoint>(
            checkpoints[^1], TypeInfo<ChatAgentRunCheckpoint>());
        Assert.Multiple(() =>
        {
            Assert.That(lastCommitted!.TurnCheckpoint!.Boundary, Is.EqualTo(AgentTurnCheckpointBoundary.ToolIntent));
            Assert.That(lastCommitted.TurnCheckpoint.CompletedRounds, Is.EqualTo(1));
            Assert.That(lastCommitted.TurnCheckpoint.EnvironmentCheckpointId, Is.Not.Null,
                "the ToolIntent flush must carry the last committed every-round capture");
            Assert.That(lastCommitted.TurnCheckpoint.Version, Is.EqualTo(3));
        });

        using (var second = Session(coordinator, Lease("run-every-round", 2)))
        {
            using var scope = ExecutionEnvironmentContext.Push(second);
            var result = await handler.ExecuteAsync(CreateContext("run-every-round", 2, checkpoints[^1]));
            Assert.That(result.Disposition, Is.EqualTo(AgentRunHandlerDisposition.Completed));
        }

        Assert.Multiple(() =>
        {
            Assert.That(mutateOneCalls, Is.EqualTo(1), "the committed round must not replay");
            Assert.That(mutateTwoCalls, Is.EqualTo(2), "the interrupted round must replay on the restored capture");
            Assert.That(seenBeforeMutateTwo, Is.EqualTo(new[] { "v1", "v1" }),
                "the replay must see the restored capture, not the uncommitted mutation");
            Assert.That(environmentProvider.GetState(handle!), Is.EqualTo("replayed"));
        });
    }

    [Test]
    public async Task Chat_suspend_resume_acquires_from_paired_capture_under_CaptureAndRelease()
    {
        var environmentProvider = new FakeExecutionEnvironmentProvider();
        var store = new InMemoryExecutionEnvironmentStore();
        var options = Options(environmentProvider, static o =>
        {
            o.CapturePolicy = EnvironmentCapturePolicy.OnSuspend;
            o.SuspendPolicy = EnvironmentSuspendPolicy.CaptureAndRelease;
        });
        var coordinator = Coordinator(store, environmentProvider, options);

        string? handle = null;
        var writeCalls = 0;
        var deployCalls = 0;
        string? stateObservedByDeploy = null;
        var chatClient = new ScriptedChatClient(
            _ => CallResponse("call-write", "write_state", new { state = "v1" }),
            _ => CallResponse("call-deploy", "deploy", new { target = "prod" }),
            messages =>
            {
                var hasDeployResult = messages
                    .SelectMany(static message => message.Contents.OfType<FunctionResultContent>())
                    .Any(static result => result.CallId == "call-deploy");
                Assert.That(hasDeployResult, Is.True);
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Deployed."));
            });

        await using var services = new ServiceCollection()
            .AddSingleton<IChatClient>(chatClient)
            .AddSingleton<IToolApprovalPolicy>(new GateNamedToolPolicy("deploy"))
            .AddMyAgentsChatRuntime()
            .BuildServiceProvider();
        var tools = new ToolsFeature()
            .Add(new AsyncTool("write_state", async (arguments, ct) =>
            {
                var state = JsonDocument.Parse(arguments).RootElement.GetProperty("state").GetString()!;
                handle = await ExecutionEnvironmentContext.Current!.GetHandleAsync(ct);
                environmentProvider.SetState(handle, state);
                writeCalls++;
                return "written";
            }))
            .Add(new AsyncTool("deploy", async (arguments, ct) =>
            {
                var environment = ExecutionEnvironmentContext.Current!;
                handle = await environment.GetHandleAsync(ct);
                stateObservedByDeploy = environmentProvider.GetState(handle);
                environmentProvider.SetState(handle, "v2");
                deployCalls++;
                return "deployed";
            }));
        var handler = ChatHandler(
            services.GetRequiredService<IAgentSessionFactory>(),
            new AgentDefinition("suspend-restore-agent", [tools]));
        var inputJson = MessagesJson("Write then deploy");

        string? suspendedCheckpointJson;
        using (var first = Session(coordinator, Lease("run-chat-suspend", 1)))
        {
            using var scope = ExecutionEnvironmentContext.Push(first);
            var context = new AgentRunContext(
                Lease("run-chat-suspend", 1, inputJson: inputJson, scopeKey: null),
                (_, _) => ValueTask.FromResult(true));
            var suspended = await handler.ExecuteAsync(context);
            Assert.That(suspended.Disposition, Is.EqualTo(AgentRunHandlerDisposition.WaitingForInput));
            suspendedCheckpointJson = suspended.CheckpointJson;

            var persisted = JsonSerializer.Deserialize<ChatAgentRunCheckpoint>(
                suspendedCheckpointJson!, TypeInfo<ChatAgentRunCheckpoint>());
            Assert.Multiple(() =>
            {
                Assert.That(persisted!.TurnCheckpoint!.Boundary, Is.EqualTo(AgentTurnCheckpointBoundary.ApprovalSuspended));
                Assert.That(persisted.TurnCheckpoint.Version, Is.EqualTo(3));
                Assert.That(persisted.TurnCheckpoint.EnvironmentCheckpointId, Is.Not.Null);
            });
            await first.ApplySuspendPolicyAsync();
        }

        var firstBinding = await store.GetAsync("run-chat-suspend");
        Assert.Multiple(() =>
        {
            Assert.That(writeCalls, Is.EqualTo(1));
            Assert.That(deployCalls, Is.EqualTo(0));
            Assert.That(firstBinding!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
            Assert.That(firstBinding.Checkpoints, Has.Count.EqualTo(1));
            Assert.That(environmentProvider.LiveHandles, Is.Empty);
        });
        var checkpointId = firstBinding!.Checkpoints[0].Id;

        using (var second = Session(coordinator, Lease("run-chat-suspend", 2, checkpointJson: suspendedCheckpointJson)))
        {
            using var scope = ExecutionEnvironmentContext.Push(second);
            var context = new AgentRunContext(
                Lease("run-chat-suspend", 2, inputJson: inputJson,
                    checkpointJson: suspendedCheckpointJson, resumeInputJson: ApprovalJson(), scopeKey: null),
                (_, _) => ValueTask.FromResult(true));
            var result = await handler.ExecuteAsync(context);
            Assert.That(result.Disposition, Is.EqualTo(AgentRunHandlerDisposition.Completed));
            await second.ApplyTerminalPolicyAsync();
        }

        Assert.Multiple(() =>
        {
            Assert.That(writeCalls, Is.EqualTo(1));
            Assert.That(deployCalls, Is.EqualTo(1));
            Assert.That(stateObservedByDeploy, Is.EqualTo("v1"),
                "the resuming run must see the environment state captured at suspension");
            Assert.That(environmentProvider.Calls.Any(call =>
                call.Operation == "Acquire" && call.CheckpointId == checkpointId), Is.True,
                "a released environment resumes by acquiring from the paired capture");
        });
    }

    [Test]
    public async Task Workflow_suspend_resume_restores_paired_environment_capture()
    {
        var environmentProvider = new FakeExecutionEnvironmentProvider();
        var store = new InMemoryExecutionEnvironmentStore();
        var options = Options(environmentProvider, static o =>
        {
            o.CapturePolicy = EnvironmentCapturePolicy.OnSuspend;
            o.SuspendPolicy = EnvironmentSuspendPolicy.CaptureAndRelease;
        });
        var coordinator = Coordinator(store, environmentProvider, options);
        var workflow = new RestoringWorkflow(environmentProvider);
        var host = new WorkflowHost(new StubSessionFactory());
        var handler = new WorkflowAgentRunHandler<WorkflowRestoreState>(
            "wf-env-restore",
            host,
            workflow,
            TypeInfo<WorkflowRestoreState>(),
            TypeInfo<WorkflowSnapshot>(),
            TypeInfo<ToolApprovalDecision>());
        var inputJson = JsonSerializer.Serialize(new WorkflowRestoreState(null), TypeInfo<WorkflowRestoreState>());

        string? firstCheckpointJson;
        using (var first = Session(coordinator, Lease("run-wf-restore", 1)))
        {
            using var scope = ExecutionEnvironmentContext.Push(first);
            var context = new AgentRunContext(
                Lease("run-wf-restore", 1, handlerId: "wf-env-restore", inputJson: inputJson, scopeKey: null),
                (_, _) => ValueTask.FromResult(true));
            var waiting = await handler.ExecuteAsync(context);
            Assert.That(waiting.Disposition, Is.EqualTo(AgentRunHandlerDisposition.WaitingForInput));
            firstCheckpointJson = waiting.CheckpointJson;
            await first.ApplySuspendPolicyAsync();
        }

        var binding = await store.GetAsync("run-wf-restore");
        Assert.Multiple(() =>
        {
            Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
            Assert.That(binding.Checkpoints, Has.Count.EqualTo(1));
            Assert.That(environmentProvider.LiveHandles, Is.Empty);
        });

        using (var second = Session(coordinator, Lease("run-wf-restore", 2, handlerId: "wf-env-restore", checkpointJson: firstCheckpointJson)))
        {
            using var scope = ExecutionEnvironmentContext.Push(second);
            var context = new AgentRunContext(
                Lease("run-wf-restore", 2, handlerId: "wf-env-restore", inputJson: "{}",
                    checkpointJson: firstCheckpointJson, resumeInputJson: "\"approved\"", scopeKey: null),
                (_, _) => ValueTask.FromResult(true));
            var completed = await handler.ExecuteAsync(context);
            Assert.That(completed.Disposition, Is.EqualTo(AgentRunHandlerDisposition.Completed));
            await second.ApplyTerminalPolicyAsync();
        }

        Assert.Multiple(() =>
        {
            Assert.That(workflow.StateBeforeResume, Is.EqualTo("wf-v1"),
                "the workflow resumed from the paired capture must see the captured state");
            Assert.That(workflow.StateAfterResume, Is.EqualTo("wf-v2"));
        });
    }

    // ------------------------------------------------------------------------------------------------------------
    // End-to-end hosted worker tests
    // ------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Worker_missing_snapshot_fails_nonretryable_without_model_or_tool_execution()
    {
        var backend = new InMemoryAgentRunBackend();
        var environmentProvider = new FakeExecutionEnvironmentProvider();
        var store = new InMemoryExecutionEnvironmentStore();
        var modelCalls = 0;
        var safeCalls = 0;
        var gatedCalls = 0;
        var chatClient = new ScriptedChatClient(
            _ =>
            {
                modelCalls++;
                return CallResponse("call-safe", "safe_state", new { state = "v1" });
            },
            _ =>
            {
                modelCalls++;
                return CallResponse("call-gated", "gated_target", new { target = "prod" });
            });
        var tools = new ToolsFeature()
            .Add(new AsyncTool("safe_state", async (arguments, ct) =>
            {
                var state = JsonDocument.Parse(arguments).RootElement.GetProperty("state").GetString()!;
                var handle = await ExecutionEnvironmentContext.Current!.GetHandleAsync(ct);
                environmentProvider.SetState(handle, state);
                safeCalls++;
                return "safe";
            }))
            .AddFunction(() =>
            {
                gatedCalls++;
                return "deployed";
            }, name: "gated_target", description: "Approval-gated target");
        var submission = await backend.SubmitAsync(new AgentRunRequest("chat-env-worker", MessagesJson("Deploy")));
        using var host = BuildChatWorkerHost(
            backend,
            store,
            environmentProvider,
            chatClient,
            new GateNamedToolPolicy("gated_target"),
            new AgentDefinition("missing-snapshot-agent", [tools]));
        await host.StartAsync();
        await WaitForRunStatusAsync(backend, submission.RunId, status => status == AgentRunStatus.WaitingForInput, TimeSpan.FromSeconds(15));
        var released = await WaitForBindingStatusAsync(store, submission.RunId, EnvironmentBindingStatus.Released, TimeSpan.FromSeconds(10));
        var checkpointId = released.Checkpoints.Single().Id;
        environmentProvider.MarkCheckpointMissing(checkpointId);
        var freshAcquiresBefore = environmentProvider.Calls.Count(call => call.Operation == "Acquire" && call.CheckpointId is null);

        Assert.That(await backend.ResumeAsync(submission.RunId, ApprovalJson()), Is.True);
        var failed = await WaitForRunStatusAsync(backend, submission.RunId, status => status == AgentRunStatus.Failed, TimeSpan.FromSeconds(15));
        await host.StopAsync();
        var failedBinding = await store.GetAsync(submission.RunId);

        Assert.Multiple(() =>
        {
            Assert.That(failed.FailureCode, Is.EqualTo(EnvironmentFailureCodes.CheckpointUnavailable));
            Assert.That(failed.Attempt, Is.EqualTo(2));
            Assert.That(failedBinding!.Status, Is.EqualTo(EnvironmentBindingStatus.Released),
                "terminal cleanup closes the dead binding when lookup confirms no environment exists");
            Assert.That(safeCalls, Is.EqualTo(1));
            Assert.That(modelCalls, Is.EqualTo(2), "no model request may run after the snapshot is found missing");
            Assert.That(gatedCalls, Is.EqualTo(0), "no tool may execute after the snapshot is found missing");
            Assert.That(environmentProvider.Calls.Count(call => call.Operation == "Acquire" && call.CheckpointId is null),
                Is.EqualTo(freshAcquiresBefore), "a missing capture must not trigger a fresh acquire");
            Assert.That(environmentProvider.Calls.Count(call => call.Operation == "Restore"), Is.EqualTo(0),
                "a released environment has no live handle to restore in place");
        });
    }

    [Test]
    public async Task Worker_capture_failure_retries_attempt_and_commits_once_capture_succeeds()
    {
        var backend = new InMemoryAgentRunBackend();
        var environmentProvider = new FakeExecutionEnvironmentProvider();
        var store = new InMemoryExecutionEnvironmentStore();
        var modelCalls = 0;
        var safeCalls = 0;
        var gatedCalls = 0;
        var chatClient = new ScriptedChatClient(
            _ =>
            {
                modelCalls++;
                return CallResponse("call-safe", "safe_capture", new { state = "v1" });
            },
            _ =>
            {
                modelCalls++;
                return CallResponse("call-capture", "gated_capture", new { target = "prod" });
            },
            _ =>
            {
                modelCalls++;
                return CallResponse("call-capture", "gated_capture", new { target = "prod" });
            });
        var tools = new ToolsFeature()
            .Add(new AsyncTool("safe_capture", async (arguments, ct) =>
            {
                var state = JsonDocument.Parse(arguments).RootElement.GetProperty("state").GetString()!;
                var handle = await ExecutionEnvironmentContext.Current!.GetHandleAsync(ct);
                environmentProvider.SetState(handle, state);
                safeCalls++;
                return "safe";
            }))
            .AddFunction(() =>
            {
                gatedCalls++;
                return "never";
            }, name: "gated_capture", description: "Gated capture");
        environmentProvider.FailNext("Capture", new IOException("transient capture failure"));
        var submission = await backend.SubmitAsync(new AgentRunRequest("chat-env-worker", MessagesJson("Capture")));
        using var host = BuildChatWorkerHost(
            backend,
            store,
            environmentProvider,
            chatClient,
            new GateNamedToolPolicy("gated_capture"),
            new AgentDefinition("capture-failure-agent", [tools]));
        await host.StartAsync();
        var record = await WaitForRunStatusAsync(backend, submission.RunId, status => status == AgentRunStatus.WaitingForInput, TimeSpan.FromSeconds(15));
        await WaitForBindingStatusAsync(store, submission.RunId, EnvironmentBindingStatus.Released, TimeSpan.FromSeconds(10));
        await host.StopAsync();

        var binding = await store.GetAsync(submission.RunId);
        Assert.Multiple(() =>
        {
            Assert.That(record.Attempt, Is.EqualTo(2));
            Assert.That(modelCalls, Is.EqualTo(3), "the failed capture attempt resumes from the committed round");
            Assert.That(safeCalls, Is.EqualTo(1), "the committed round must not re-execute");
            Assert.That(gatedCalls, Is.EqualTo(0));
            Assert.That(environmentProvider.Calls.Count(call => call.Operation == "Capture"), Is.EqualTo(2));
            Assert.That(environmentProvider.Calls.Count(call => call.Operation == "Acquire"), Is.EqualTo(1),
                "the retry reattaches the environment acquired by the first attempt rather than acquiring fresh");
            Assert.That(binding!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
            Assert.That(binding.Checkpoints, Has.Count.EqualTo(1),
                "only the successful capture is recorded");
        });
    }

    [TestCase(EnvironmentSuspendPolicy.Suspend)]
    [TestCase(EnvironmentSuspendPolicy.KeepRunning)]
    public async Task Worker_suspend_policy_is_applied_and_resume_reattaches(EnvironmentSuspendPolicy policy)
    {
        var backend = new InMemoryAgentRunBackend();
        var environmentProvider = new FakeExecutionEnvironmentProvider();
        var store = new InMemoryExecutionEnvironmentStore();
        var submission = await backend.SubmitAsync(new AgentRunRequest("env-policy", "{}"));
        var handler = new HandleRecordingHandler("env-policy", environmentProvider);
        using var host = BuildCustomWorkerHost(backend, store, environmentProvider, handler, env => env.SuspendPolicy = policy);
        await host.StartAsync();
        await WaitForRunStatusAsync(backend, submission.RunId, status => status == AgentRunStatus.WaitingForInput, TimeSpan.FromSeconds(15));

        var expectedStatus = policy == EnvironmentSuspendPolicy.Suspend
            ? EnvironmentBindingStatus.Suspended
            : EnvironmentBindingStatus.Active;
        var binding = await WaitForBindingStatusAsync(store, submission.RunId, expectedStatus, TimeSpan.FromSeconds(10));
        var firstHandle = handler.Handles.Single();
        var probe = await environmentProvider.ProbeAsync(firstHandle);
        Assert.Multiple(() =>
        {
            Assert.That(binding.Handle, Is.EqualTo(firstHandle));
            Assert.That(environmentProvider.Calls.Any(call => call.Operation == "Release"), Is.False);
            Assert.That(probe,
                Is.EqualTo(policy == EnvironmentSuspendPolicy.Suspend ? EnvironmentProbe.Suspended : EnvironmentProbe.Running));
            Assert.That(environmentProvider.Calls.Any(call => call.Operation == "Suspend"),
                Is.EqualTo(policy == EnvironmentSuspendPolicy.Suspend));
        });

        Assert.That(await backend.ResumeAsync(submission.RunId, "\"go\""), Is.True);
        await WaitForRunStatusAsync(backend, submission.RunId, status => status == AgentRunStatus.Succeeded, TimeSpan.FromSeconds(15));
        await WaitForBindingStatusAsync(store, submission.RunId, EnvironmentBindingStatus.Released, TimeSpan.FromSeconds(10));
        await host.StopAsync();

        var finalBinding = await store.GetAsync(submission.RunId);
        var resumedHandles = handler.Handles.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(resumedHandles, Has.Length.EqualTo(2));
            Assert.That(resumedHandles[1], Is.EqualTo(firstHandle), "resume must reattach the same environment");
            Assert.That(environmentProvider.Calls.Count(call => call.Operation == "Acquire"), Is.EqualTo(1));
            Assert.That(environmentProvider.Calls.Count(call => call.Operation == "Resume"),
                Is.EqualTo(policy == EnvironmentSuspendPolicy.Suspend ? 1 : 0));
            Assert.That(environmentProvider.Calls.Count(call => call.Operation == "Release"), Is.EqualTo(1));
            Assert.That(finalBinding!.Status, Is.EqualTo(EnvironmentBindingStatus.Released));
        });
    }

    private static IHost BuildChatWorkerHost(
        IAgentRunBackend backend,
        IExecutionEnvironmentStore store,
        FakeExecutionEnvironmentProvider environmentProvider,
        IChatClient chatClient,
        IToolApprovalPolicy approvalPolicy,
        AgentDefinition definition)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(chatClient);
        builder.Services.AddSingleton(approvalPolicy);
        builder.Services.AddMyAgentsChatRuntime();
        builder.Services.AddSingleton(backend);
        builder.Services.AddSingleton<IAgentRunHandler>(provider => ChatHandler(
            provider.GetRequiredService<IAgentSessionFactory>(),
            definition,
            handlerId: "chat-env-worker"));
        builder.Services.AddMyAgentsRunWorker(ConfigureWorker);
        builder.Services.AddExecutionEnvironments(env =>
        {
            env.UseStore(store);
            env.AddProvider(environmentProvider);
            env.UseSpec(environmentProvider.ProviderId, "test-template");
            env.CapturePolicy = EnvironmentCapturePolicy.OnSuspend;
            env.SuspendPolicy = EnvironmentSuspendPolicy.CaptureAndRelease;
            env.TerminalPolicy = EnvironmentTerminalPolicy.Release;
        });
        return builder.Build();
    }

    private static IHost BuildCustomWorkerHost(
        IAgentRunBackend backend,
        IExecutionEnvironmentStore store,
        FakeExecutionEnvironmentProvider environmentProvider,
        IAgentRunHandler handler,
        Action<ExecutionEnvironmentBuilder> configureEnvironment)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(backend);
        builder.Services.AddSingleton(handler);
        builder.Services.AddMyAgentsRunWorker(ConfigureWorker);
        builder.Services.AddExecutionEnvironments(env =>
        {
            env.UseStore(store);
            env.AddProvider(environmentProvider);
            env.UseSpec(environmentProvider.ProviderId, "test-template");
            env.CapturePolicy = EnvironmentCapturePolicy.OnSuspend;
            env.SuspendPolicy = EnvironmentSuspendPolicy.CaptureAndRelease;
            env.TerminalPolicy = EnvironmentTerminalPolicy.Release;
            configureEnvironment(env);
        });
        return builder.Build();
    }

    private static void ConfigureWorker(AgentRunWorkerOptions options)
    {
        options.MaxConcurrentRuns = 1;
        options.IdlePollInterval = TimeSpan.FromMilliseconds(20);
        options.LeaseDuration = TimeSpan.FromSeconds(30);
        options.LeaseRenewalInterval = TimeSpan.FromSeconds(10);
        options.BaseRetryDelay = TimeSpan.FromMilliseconds(10);
        options.MaximumRetryDelay = TimeSpan.FromMilliseconds(50);
    }

    private static async Task<AgentRunRecord> WaitForRunStatusAsync(
        IAgentRunBackend backend,
        string runId,
        Func<AgentRunStatus, bool> predicate,
        TimeSpan timeout)
    {
        var giveUpAt = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < giveUpAt)
        {
            var record = await backend.GetAsync(runId);
            if (record is not null && predicate(record.Status))
                return record;
            await Task.Delay(20);
        }
        Assert.Fail($"Run '{runId}' did not reach the expected status within {timeout}.");
        throw new InvalidOperationException();
    }

    private static async Task<ExecutionEnvironmentBinding> WaitForBindingStatusAsync(
        IExecutionEnvironmentStore store,
        string runId,
        EnvironmentBindingStatus status,
        TimeSpan timeout)
    {
        var giveUpAt = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < giveUpAt)
        {
            var binding = await store.GetAsync(runId);
            if (binding is not null && binding.Status == status)
                return binding;
            await Task.Delay(20);
        }
        Assert.Fail($"Binding '{runId}' did not reach {status} within {timeout}.");
        throw new InvalidOperationException();
    }

    private sealed class HandleRecordingHandler(
        string handlerId,
        FakeExecutionEnvironmentProvider provider) : IAgentRunHandler
    {
        public ConcurrentQueue<string> Handles { get; } = new();

        public string HandlerId => handlerId;

        public async ValueTask<AgentRunHandlerResult> ExecuteAsync(
            AgentRunContext context,
            CancellationToken cancellationToken = default)
        {
            var environment = ExecutionEnvironmentContext.Current
                ?? throw new InvalidOperationException("No ambient environment.");
            var handle = await environment.GetHandleAsync(cancellationToken);
            Handles.Enqueue(handle);
            if (context.CheckpointJson is null)
            {
                provider.SetState(handle, "waiting");
                return AgentRunHandlerResult.WaitingForInput("{\"waiting\":true}", "input");
            }
            provider.SetState(handle, "resumed");
            return AgentRunHandlerResult.Completed("{\"done\":true}");
        }
    }

    private sealed class AsyncTool(string name, Func<string, CancellationToken, Task<string>> invoke) : ITool
    {
        public string Name => name;

        public string? Description => "Test environment tool";

        public string? ParametersSchemaJson => "{\"type\":\"object\"}";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
            => new(invoke(jsonArguments, cancellationToken));
    }

    private sealed class GateNamedToolPolicy(string gatedTool) : IToolApprovalPolicy
    {
        public ValueTask<ToolApprovalDecision> DecideAsync(ToolApprovalRequest request, CancellationToken cancellationToken = default)
        {
            var status = string.Equals(request.ToolName, gatedTool, StringComparison.OrdinalIgnoreCase)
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
                yield return new ChatResponseUpdate(message.Role, message.Contents);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed record WorkflowRestoreState(string? Reply);

    private sealed class RestoringWorkflow(FakeExecutionEnvironmentProvider provider) : IWorkflow<WorkflowRestoreState>
    {
        public string? StateBeforeResume { get; private set; }
        public string? StateAfterResume { get; private set; }

        public string Id => "env-restoring";
        public int StateVersion => 1;

        public async ValueTask RunAsync(IWorkflowSession<WorkflowRestoreState> session, CancellationToken cancellationToken = default)
        {
            var environment = ExecutionEnvironmentContext.Current
                ?? throw new InvalidOperationException("No ambient environment.");
            var handle = await environment.GetHandleAsync(cancellationToken);
            var pending = session.GetPendingHumanInput();
            if (pending?.Reply is null)
            {
                provider.SetState(handle, "wf-v1");
                throw new HumanInputRequiredException(
                    session.CreateSnapshot() with { PendingHumanInput = new HumanInputRequest("ask", "Approve workflow") });
            }

            StateBeforeResume = provider.GetState(handle);
            provider.SetState(handle, "wf-v2");
            StateAfterResume = provider.GetState(handle);
            session.State = new WorkflowRestoreState(pending.Reply);
        }
    }

    private sealed class StubSessionFactory : IAgentSessionFactory
    {
        public IAgentSession CreateSession(string sessionId, AgentDefinition definition)
            => new StubSession(sessionId);

        private sealed class StubSession(string sessionId) : IAgentSession
        {
            public string SessionId => sessionId;
            public IReadOnlyList<IAgentCapability> Capabilities => [];

            public ValueTask<AgentTurnResult> InvokeAsync(IReadOnlyList<AgentMessage> messages, CancellationToken cancellationToken = default)
                => ValueTask.FromResult(new AgentTurnResult([], new AgentTurnTelemetry(TimeSpan.Zero)));

            public ValueTask<AgentTurnResult> InvokeAsync(
                IReadOnlyList<AgentMessage> messages,
                Action<AgentTurnContext>? configureContext,
                CancellationToken cancellationToken = default)
                => ValueTask.FromResult(new AgentTurnResult([], new AgentTurnTelemetry(TimeSpan.Zero)));

            public IAsyncEnumerable<AgentTurnResult> InvokeStreamingAsync(IReadOnlyList<AgentMessage> messages, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
