using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Workflows;
using MyAgents.Runtime.Chat;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class MultiModelRoutingAndAgentsTests
{
    private sealed class MockChatClient : IChatClient
    {
        private readonly Func<IEnumerable<ChatMessage>, ChatResponse> _handler;
        private readonly string _streamingText;

        public MockChatClient(Func<IEnumerable<ChatMessage>, ChatResponse> handler, string streamingText = "mock update")
        {
            _handler = handler;
            _streamingText = streamingText;
        }

        public ChatClientMetadata Metadata => new("MockChatClient");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_handler(messages));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return new ChatResponseUpdate { Contents = [new TextContent(_streamingText)] };
        }

        public void Dispose() { }
    }

    private sealed class RecordingTelemetrySink : ITokenCostTelemetrySink
    {
        public List<ModelRoutingCostMetrics> Recorded { get; } = [];

        public ValueTask RecordMetricsAsync(ModelRoutingCostMetrics metrics, CancellationToken cancellationToken = default)
        {
            Recorded.Add(metrics);
            return ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task MultiModelRoutingChatClient_routes_by_heuristic_and_enforces_quota()
    {
        var economyClient = new MockChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "economy-response"))
        {
            Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 }
        });

        var standardClient = new MockChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "standard-response"))
        {
            Usage = new UsageDetails { InputTokenCount = 50, OutputTokenCount = 20 }
        });

        var advancedClient = new MockChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "advanced-response"))
        {
            Usage = new UsageDetails { InputTokenCount = 500, OutputTokenCount = 100 }
        });

        var sink = new RecordingTelemetrySink();
        var candidates = new List<ModelCandidate>
        {
            new("model-eco", economyClient, ModelTier.Economy, new ModelPricing("model-eco", 0.5m, 1.5m)),
            new("model-std", standardClient, ModelTier.Standard, new ModelPricing("model-std", 2.0m, 5.0m)),
            new("model-adv", advancedClient, ModelTier.Advanced, new ModelPricing("model-adv", 10.0m, 30.0m))
        };

        var options = new MultiModelRoutingOptions
        {
            MaxTokensPerTurn = 200 // will be violated if advanced client is called with >200 tokens
        };

        var router = new MultiModelRoutingChatClient(candidates, options, sink);

        // 1. Low complexity query -> Economy
        var ecoResponse = await router.GetResponseAsync([new ChatMessage(ChatRole.User, "extract and format json")]);
        Assert.That(ecoResponse.Messages[0].Text, Is.EqualTo("economy-response"));
        Assert.That(sink.Recorded.Last().SelectedTier, Is.EqualTo(ModelTier.Economy));

        // 2. Standard query -> Standard
        var stdResponse = await router.GetResponseAsync([new ChatMessage(ChatRole.User, "Please write a summary of the quarterly financial results.")]);
        Assert.That(stdResponse.Messages[0].Text, Is.EqualTo("standard-response"));
        Assert.That(sink.Recorded.Last().SelectedTier, Is.EqualTo(ModelTier.Standard));

        // 3. High complexity query -> Advanced, but triggers turn quota!
        var highComplexityText = "We need an in-depth architecture review for distributed consensus and formal proof " + new string('x', 2600);
        var quotaEx = Assert.ThrowsAsync<TokenBudgetQuotaException>(async () =>
            await router.GetResponseAsync([new ChatMessage(ChatRole.User, highComplexityText)]));

        Assert.That(quotaEx!.QuotaLimit, Is.EqualTo(200));
    }

    [Test]
    public async Task MultiModelRoutingChatClient_cascades_to_fallback_on_primary_failure()
    {
        var primaryFaulty = new MockChatClient(_ => throw new HttpRequestException("Primary provider unavailable"));
        var fallbackClient = new MockChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "fallback-recovered"))
        {
            Usage = new UsageDetails { InputTokenCount = 20, OutputTokenCount = 10 }
        });

        var sink = new RecordingTelemetrySink();
        var candidates = new List<ModelCandidate>
        {
            new("model-primary", primaryFaulty, ModelTier.Standard),
            new("model-backup", fallbackClient, ModelTier.Standard, IsFallback: true)
        };

        var router = new MultiModelRoutingChatClient(candidates, new MultiModelRoutingOptions { EnableFallbackCascade = true }, sink);
        var response = await router.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")]);

        Assert.Multiple(() =>
        {
            Assert.That(response.Messages[0].Text, Is.EqualTo("fallback-recovered"));
            Assert.That(sink.Recorded, Has.Count.EqualTo(1));
            Assert.That(sink.Recorded[0].FallbackTriggered, Is.True);
            Assert.That(sink.Recorded[0].SelectedModelId, Is.EqualTo("model-backup"));
        });
    }

    [Test]
    public async Task MultiModelRoutingChatClient_receives_session_id_and_enforces_session_quota_behind_agent_runtime()
    {
        var provider = new MockChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 50 }
        });
        var sink = new RecordingTelemetrySink();
        var router = new MultiModelRoutingChatClient(
            [new ModelCandidate("standard", provider, ModelTier.Standard)],
            new MultiModelRoutingOptions { MaxTokensPerSession = 100 },
            sink);
        using var services = new ServiceCollection().BuildServiceProvider();
        var runtime = new ChatClientRuntime(router, Options.Create(new ChatClientRuntimeOptions()));
        await using var session = await new DefaultAgentSessionFactory(runtime, services)
            .CreateSessionAsync("budgeted", new AgentDefinition("agent", []));

        await session.InvokeAsync([AgentMessage.FromText("user", "first")]);

        Assert.ThrowsAsync<TokenBudgetQuotaException>(async () =>
            await session.InvokeAsync([AgentMessage.FromText("user", "second")]));
        Assert.Multiple(() =>
        {
            Assert.That(sink.Recorded, Has.Count.EqualTo(1));
            Assert.That(sink.Recorded[0].SessionId, Is.EqualTo("budgeted"));
        });
    }

    [Test]
    public async Task MultiModelRoutingChatClient_streaming_enforces_turn_quota()
    {
        var provider = new MockChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "unused")),
            streamingText: new string('x', 400));
        var router = new MultiModelRoutingChatClient(
            [new ModelCandidate("standard", provider, ModelTier.Standard)],
            new MultiModelRoutingOptions { MaxTokensPerTurn = 10 });

        var exception = Assert.ThrowsAsync<TokenBudgetQuotaException>(async () =>
        {
            await foreach (var _ in router.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]))
            {
            }
        });

        Assert.That(exception!.QuotaLimit, Is.EqualTo(10));
    }

    [Test]
    public async Task HierarchicalSubagentDispatcher_dispatches_forks_and_guards_depth()
    {
        var runtime = new InMemoryAgentRuntime()
            .ForAgent("sub-analyst", q => q
                .EnqueueResponse("analyst findings")
                .EnqueueResponse("forked background findings"));

        var services = new ServiceCollection().BuildServiceProvider();
        var factory = new DefaultAgentSessionFactory(runtime, services);
        var subagentDef = new AgentDefinition("sub-analyst", []);

        var dispatcher = new HierarchicalSubagentDispatcher(
            factory,
            [subagentDef],
            new SubagentOrchestratorOptions { MaxDelegationDepth = 2 });

        // Synchronous delegation
        var task = new SubagentTask(
            TaskId: "task-1",
            TargetAgentName: "sub-analyst",
            Instructions: "Analyze logs",
            CurrentDepth: 1);

        var result = await dispatcher.DelegateAsync(task);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(SubagentExecutionState.Completed));
            Assert.That(result.FinalOutput, Is.EqualTo("analyst findings"));
        });

        // Depth guard
        var deepTask = task with { CurrentDepth = 3 };
        Assert.ThrowsAsync<MaxDelegationDepthExceededException>(async () =>
            await dispatcher.DelegateAsync(deepTask));

        // Background Fork
        var forkTask = task with { TaskId = "task-fork", Instructions = "Background research" };
        var handle = await dispatcher.ForkAsync(forkTask);
        Assert.That(handle.TaskId, Is.EqualTo("task-fork"));

        // Wait for background completion, stopping early on any terminal state so a failed fork
        // is reported immediately rather than after the full poll budget.
        var forkResult = await WaitForTerminalResultAsync(dispatcher, "task-fork", TimeSpan.FromSeconds(10));

        Assert.That(forkResult.Status, Is.EqualTo(SubagentExecutionState.Completed));
        Assert.That(forkResult.FinalOutput, Is.EqualTo("forked background findings"));
    }

    [Test]
    public async Task HierarchicalSubagentDispatcher_fork_to_unknown_target_becomes_failed()
    {
        var runtime = new InMemoryAgentRuntime();
        var services = new ServiceCollection().BuildServiceProvider();
        var factory = new DefaultAgentSessionFactory(runtime, services);
        using var dispatcher = new HierarchicalSubagentDispatcher(
            factory,
            [new AgentDefinition("sub-analyst", [])],
            new SubagentOrchestratorOptions { MaxDelegationDepth = 2 });

        var handle = await dispatcher.ForkAsync(new SubagentTask(
            TaskId: "fork-unknown-target",
            TargetAgentName: "nobody",
            Instructions: "go",
            CurrentDepth: 1));

        var result = await WaitForTerminalResultAsync(dispatcher, handle.TaskId, TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(SubagentExecutionState.Failed));
            Assert.That(result.ErrorMessage, Does.Contain("nobody"));
        });
    }

    [Test]
    public async Task HierarchicalSubagentDispatcher_fork_exceeding_depth_becomes_failed()
    {
        var runtime = new InMemoryAgentRuntime();
        var services = new ServiceCollection().BuildServiceProvider();
        var factory = new DefaultAgentSessionFactory(runtime, services);
        using var dispatcher = new HierarchicalSubagentDispatcher(
            factory,
            [new AgentDefinition("sub-analyst", [])],
            new SubagentOrchestratorOptions { MaxDelegationDepth = 2 });

        var handle = await dispatcher.ForkAsync(new SubagentTask(
            TaskId: "fork-too-deep",
            TargetAgentName: "sub-analyst",
            Instructions: "go",
            CurrentDepth: 3));

        var result = await WaitForTerminalResultAsync(dispatcher, handle.TaskId, TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(SubagentExecutionState.Failed));
            Assert.That(result.ErrorMessage, Does.Contain("depth limit"));
        });
    }

    /// <summary>
    /// Decorates a real session factory so every child invocation is held for a fixed delay,
    /// simulating a slow subagent without depending on the runtime's own timing.
    /// </summary>
    private sealed class DelayedSessionFactory : IAgentSessionFactory
    {
        private readonly IAgentSessionFactory _inner;
        private readonly TimeSpan _delay;

        public DelayedSessionFactory(IAgentSessionFactory inner, TimeSpan delay)
        {
            _inner = inner;
            _delay = delay;
        }

        public IAgentSession CreateSession(string sessionId, AgentDefinition definition)
            => new DelayedSession(_inner.CreateSession(sessionId, definition), _delay);

        private sealed class DelayedSession : IAgentSession
        {
            private readonly IAgentSession _inner;
            private readonly TimeSpan _delay;

            public DelayedSession(IAgentSession inner, TimeSpan delay)
            {
                _inner = inner;
                _delay = delay;
            }

            public string SessionId => _inner.SessionId;
            public IReadOnlyList<IAgentCapability> Capabilities => _inner.Capabilities;

            public async ValueTask<AgentTurnResult> InvokeAsync(
                IReadOnlyList<AgentMessage> messages,
                CancellationToken cancellationToken = default)
            {
                await Task.Delay(_delay, cancellationToken).ConfigureAwait(false);
                return await _inner.InvokeAsync(messages, cancellationToken).ConfigureAwait(false);
            }

            public IAsyncEnumerable<AgentTurnResult> InvokeStreamingAsync(
                IReadOnlyList<AgentMessage> messages,
                CancellationToken cancellationToken = default)
                => _inner.InvokeStreamingAsync(messages, cancellationToken);

            public void Dispose() => _inner.Dispose();

            public ValueTask DisposeAsync() => _inner.DisposeAsync();
        }
    }

    [Test]
    public async Task HierarchicalSubagentDispatcher_fork_reaches_terminal_state_when_child_is_slower_than_poll_budget()
    {
        var runtime = new InMemoryAgentRuntime()
            .ForAgent("sub-analyst", q => q.EnqueueResponse("forked background findings"));

        var services = new ServiceCollection().BuildServiceProvider();
        var factory = new DelayedSessionFactory(
            new DefaultAgentSessionFactory(runtime, services),
            TimeSpan.FromMilliseconds(1500));
        var subagentDef = new AgentDefinition("sub-analyst", []);

        using var dispatcher = new HierarchicalSubagentDispatcher(
            factory,
            [subagentDef],
            new SubagentOrchestratorOptions { MaxDelegationDepth = 2 });

        var handle = await dispatcher.ForkAsync(new SubagentTask(
            TaskId: "task-slow-fork",
            TargetAgentName: "sub-analyst",
            Instructions: "Background research",
            CurrentDepth: 1));

        var forkResult = await WaitForTerminalResultAsync(dispatcher, handle.TaskId, TimeSpan.FromSeconds(10));

        Assert.That(forkResult.Status, Is.EqualTo(SubagentExecutionState.Completed));
        Assert.That(forkResult.FinalOutput, Is.EqualTo("forked background findings"));
    }

    /// <summary>
    /// Polls a background task until it reaches a terminal state. Throws when the task is unknown,
    /// or when it is still non-terminal at the deadline (naming the last observed status), so a
    /// stuck or slow fork can never be mistaken for a pass.
    /// </summary>
    private static async Task<SubagentResult> WaitForTerminalResultAsync(
        ISubagentDispatcher dispatcher,
        string taskId,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            var result = await dispatcher.GetTaskResultAsync(taskId);
            if (result is null)
                throw new InvalidOperationException($"Background task '{taskId}' is unknown to the dispatcher.");

            if (result.Status is SubagentExecutionState.Completed
                or SubagentExecutionState.Failed
                or SubagentExecutionState.Canceled)
                return result;

            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException(
                    $"Background task '{taskId}' did not reach a terminal state within {timeout.TotalSeconds:F0}s; last status was {result.Status}.");

            await Task.Delay(50);
        }
    }

    [Test]
    public async Task GroupChat_executes_multi_turn_round_robin_with_termination()
    {
        var runtime = new InMemoryAgentRuntime()
            .ForAgent("Alice", q => q.EnqueueResponse("Hello Bob").EnqueueResponse("I agree"))
            .ForAgent("Bob", q => q.EnqueueResponse("Hello Alice. COMPLETE"));

        var services = new ServiceCollection().BuildServiceProvider();
        var factory = new DefaultAgentSessionFactory(runtime, services);

        var aliceDef = new AgentDefinition("Alice", []);
        var bobDef = new AgentDefinition("Bob", []);

        var groupChat = new GroupChat(
            new GroupChatOptions(
                Agents: [aliceDef, bobDef],
                MaxTurns: 10,
                Termination: new ContainsTextTermination("COMPLETE")),
            factory);

        var result = await groupChat.RunAsync([AgentMessage.FromText("user", "Start conversation")]);

        Assert.Multiple(() =>
        {
            // Initial + Alice (turn 1) + Bob (turn 2 with COMPLETE)
            Assert.That(result.TotalTurns, Is.EqualTo(2));
            Assert.That(result.LastSpeaker, Is.EqualTo("Bob"));
            Assert.That(result.Conversation.Last().Content, Does.Contain("COMPLETE"));
        });
    }

    private sealed class ContainsTextTermination(string text) : ITerminationCondition
    {
        public bool ShouldTerminate(AgentTurnResult result, int hopsCompletedSoFar)
        {
            return result.Output.Any(m => m.Content?.Contains(text, StringComparison.OrdinalIgnoreCase) == true);
        }
    }

    [Test]
    public async Task SubagentTools_delegate_to_subagent_enforces_MaxDelegationDepth_and_prefixes_session_ids()
    {
        var recordedSessions = new ConcurrentQueue<string>();
        HierarchicalSubagentDispatcher? dispatcher = null;
        var sessionFactory = new ToolInvokingSubagentSessionFactory(
            "delegate_to_subagent",
            sessionId => recordedSessions.Enqueue(sessionId));

        var definition = new AgentDefinition(
            "looper",
            [new SubagentDelegationFeature(new LazyDispatcherProxy(() => dispatcher!))]);

        dispatcher = new HierarchicalSubagentDispatcher(
            sessionFactory,
            [definition],
            new SubagentOrchestratorOptions
            {
                MaxDelegationDepth = 3,
                PrefixSubagentSessionId = true,
            });

        var result = await dispatcher.DelegateAsync(
            new SubagentTask("root-task", "looper", "start", ParentSessionId: "root", CurrentDepth: 1));

        Assert.That(result.Status, Is.EqualTo(SubagentExecutionState.Completed));
        using var finalDoc = JsonDocument.Parse(result.FinalOutput!);
        Assert.That(finalDoc.RootElement.GetProperty("status").GetString(), Is.EqualTo("completed"));

        // Walk down the nested tool outputs to the leaf where depth 4 was rejected.
        var leaf = finalDoc.RootElement;
        while (leaf.TryGetProperty("output", out var nested) && nested.ValueKind == JsonValueKind.String)
        {
            leaf = JsonDocument.Parse(nested.GetString()!).RootElement;
        }

        Assert.Multiple(() =>
        {
            Assert.That(leaf.GetProperty("status").GetString(), Is.EqualTo("error"));
            Assert.That(leaf.GetProperty("error").GetString(), Does.Contain("Subagent delegation depth limit exceeded"));
            Assert.That(recordedSessions.Count, Is.EqualTo(3));
        });

        var sessions = recordedSessions.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(sessions[0], Does.StartWith("root:sub:looper:"));
            Assert.That(sessions[1], Does.StartWith($"{sessions[0]}:sub:looper:"));
            Assert.That(sessions[2], Does.StartWith($"{sessions[1]}:sub:looper:"));
        });
    }

    [Test]
    public async Task SubagentTools_fork_subagent_enforces_MaxDelegationDepth_synchronously()
    {
        var recordedSessions = new ConcurrentQueue<string>();
        HierarchicalSubagentDispatcher? dispatcher = null;
        var sessionFactory = new ToolInvokingSubagentSessionFactory(
            "fork_subagent",
            sessionId => recordedSessions.Enqueue(sessionId));

        var definition = new AgentDefinition(
            "looper",
            [new SubagentDelegationFeature(new LazyDispatcherProxy(() => dispatcher!))]);

        dispatcher = new HierarchicalSubagentDispatcher(
            sessionFactory,
            [definition],
            new SubagentOrchestratorOptions
            {
                MaxDelegationDepth = 2,
                PrefixSubagentSessionId = true,
            });

        // Depth 1 -> forks Depth 2 -> tries to fork Depth 3, which must fail synchronously with status=error.
        var handle = await dispatcher.ForkAsync(
            new SubagentTask("root-fork", "looper", "start", ParentSessionId: "root", CurrentDepth: 1));

        var rootResult = await WaitForTerminalResultAsync(dispatcher, handle.TaskId, TimeSpan.FromSeconds(10));
        Assert.That(rootResult.Status, Is.EqualTo(SubagentExecutionState.Completed));

        using var depth1Output = JsonDocument.Parse(rootResult.FinalOutput!);
        Assert.That(depth1Output.RootElement.GetProperty("status").GetString(), Is.EqualTo("running"));
        var depth2TaskId = depth1Output.RootElement.GetProperty("task_id").GetString()!;

        var depth2Result = await WaitForTerminalResultAsync(dispatcher, depth2TaskId, TimeSpan.FromSeconds(10));
        Assert.That(depth2Result.Status, Is.EqualTo(SubagentExecutionState.Completed));

        using var depth2Output = JsonDocument.Parse(depth2Result.FinalOutput!);
        Assert.Multiple(() =>
        {
            Assert.That(depth2Output.RootElement.GetProperty("status").GetString(), Is.EqualTo("error"));
            Assert.That(depth2Output.RootElement.GetProperty("error").GetString(), Does.Contain("Subagent delegation depth limit exceeded"));
            Assert.That(recordedSessions.Count, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task SubagentTools_parallel_siblings_preserve_independent_depth_frames()
    {
        var recordedSessions = new ConcurrentQueue<string>();
        HierarchicalSubagentDispatcher? dispatcher = null;
        var sessionFactory = new ToolInvokingSubagentSessionFactory(
            "delegate_to_subagent",
            sessionId => recordedSessions.Enqueue(sessionId));

        var definition = new AgentDefinition(
            "looper",
            [new SubagentDelegationFeature(new LazyDispatcherProxy(() => dispatcher!))]);

        dispatcher = new HierarchicalSubagentDispatcher(
            sessionFactory,
            [definition],
            new SubagentOrchestratorOptions
            {
                MaxDelegationDepth = 2,
                PrefixSubagentSessionId = true,
            });

        var siblingTasks = Enumerable.Range(0, 4)
            .Select(i => dispatcher.DelegateAsync(
                new SubagentTask($"sib-{i}", "looper", "go", ParentSessionId: $"parent-{i}", CurrentDepth: 1)).AsTask())
            .ToArray();

        var results = await Task.WhenAll(siblingTasks);
        Assert.That(results.All(r => r.Status == SubagentExecutionState.Completed), Is.True);
        Assert.That(recordedSessions.Count, Is.EqualTo(8));
    }

    [Test]
    public async Task SubagentTools_streaming_delegation_enforces_MaxDelegationDepth()
    {
        var recordedSessions = new ConcurrentQueue<string>();
        HierarchicalSubagentDispatcher? dispatcher = null;
        var sessionFactory = new ToolInvokingSubagentSessionFactory(
            "delegate_to_subagent",
            sessionId => recordedSessions.Enqueue(sessionId));

        var definition = new AgentDefinition(
            "looper",
            [new SubagentDelegationFeature(new LazyDispatcherProxy(() => dispatcher!))]);

        dispatcher = new HierarchicalSubagentDispatcher(
            sessionFactory,
            [definition],
            new SubagentOrchestratorOptions
            {
                MaxDelegationDepth = 2,
                PrefixSubagentSessionId = true,
            });

        var outputs = new List<AgentTurnResult>();
        await foreach (var turn in dispatcher.DelegateStreamingAsync(
            new SubagentTask("stream-root", "looper", "start", ParentSessionId: "root", CurrentDepth: 1)))
        {
            outputs.Add(turn);
        }

        Assert.That(outputs, Has.Count.EqualTo(1));
        using var doc1 = JsonDocument.Parse(outputs[0].Output[0].Content!);
        using var doc2 = JsonDocument.Parse(doc1.RootElement.GetProperty("output").GetString()!);
        Assert.Multiple(() =>
        {
            Assert.That(doc2.RootElement.GetProperty("status").GetString(), Is.EqualTo("error"));
            Assert.That(doc2.RootElement.GetProperty("error").GetString(), Does.Contain("Subagent delegation depth limit exceeded"));
            Assert.That(recordedSessions.Count, Is.EqualTo(2));
        });
    }

    private sealed class LazyDispatcherProxy(Func<ISubagentDispatcher> resolve) : ISubagentDispatcher
    {
        public ValueTask<SubagentResult> DelegateAsync(SubagentTask task, CancellationToken cancellationToken = default)
            => resolve().DelegateAsync(task, cancellationToken);

        public IAsyncEnumerable<AgentTurnResult> DelegateStreamingAsync(SubagentTask task, CancellationToken cancellationToken = default)
            => resolve().DelegateStreamingAsync(task, cancellationToken);

        public ValueTask<SubagentTaskHandle> ForkAsync(SubagentTask task, CancellationToken cancellationToken = default)
            => resolve().ForkAsync(task, cancellationToken);

        public ValueTask<SubagentResult?> GetTaskResultAsync(string taskId, CancellationToken cancellationToken = default)
            => resolve().GetTaskResultAsync(taskId, cancellationToken);

        public ValueTask<bool> CancelTaskAsync(string taskId, CancellationToken cancellationToken = default)
            => resolve().CancelTaskAsync(taskId, cancellationToken);

        public IReadOnlyList<string> GetAvailableSubagentNames()
            => resolve().GetAvailableSubagentNames();

        public AgentDefinition? GetSubagentDefinition(string agentName)
            => resolve().GetSubagentDefinition(agentName);
    }

    private sealed class ToolInvokingSubagentSessionFactory(
        string toolName,
        Action<string> onInvoke) : IAgentSessionFactory
    {
        private int _invocationCount;

        public IAgentSession CreateSession(string sessionId, AgentDefinition definition)
            => new ToolInvokingSession(sessionId, definition, toolName, onInvoke, () => Interlocked.Increment(ref _invocationCount));

        private sealed class ToolInvokingSession(
            string sessionId,
            AgentDefinition definition,
            string toolName,
            Action<string> onInvoke,
            Func<int> nextInvocation) : IAgentSession
        {
            public string SessionId => sessionId;
            public IReadOnlyList<IAgentCapability> Capabilities => [];

            public async ValueTask<AgentTurnResult> InvokeAsync(
                IReadOnlyList<AgentMessage> messages,
                CancellationToken cancellationToken = default)
            {
                if (nextInvocation() > 20)
                {
                    throw new InvalidOperationException("Unbounded subagent recursion detected in test.");
                }

                onInvoke(sessionId);

                var assembly = new AgentAssembly();
                foreach (var feature in definition.Features)
                {
                    feature.Contribute(assembly);
                }

                var tool = assembly.Tools.Build().First(t => t.Name == toolName);
                var payload = JsonSerializer.Serialize(new { target_agent = definition.Name, instructions = "step" });
                var toolOutput = await tool.InvokeAsync(payload, cancellationToken).ConfigureAwait(false);
                return new AgentTurnResult(
                    [AgentMessage.FromText("assistant", toolOutput)],
                    new AgentTurnTelemetry(TimeSpan.Zero));
            }

            public async IAsyncEnumerable<AgentTurnResult> InvokeStreamingAsync(
                IReadOnlyList<AgentMessage> messages,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                yield return await InvokeAsync(messages, cancellationToken).ConfigureAwait(false);
            }

            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
