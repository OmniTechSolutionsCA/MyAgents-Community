using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class RuntimeBudgetHardeningTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task Tool_call_budget_handles_int_max_boundary_without_overflow(bool streaming)
    {
        var tool = new CountingTool("work");
        var client = new QueueChatClient(_ => ToolCallResponse("call-1", "work"));
        var resume = new TurnResumeState(new AgentTurnCheckpoint(
            Version: 2,
            CompletedRounds: 1,
            Transcript: [new AgentTurnCheckpointMessage("user", "run")],
            ToolCallCount: int.MaxValue));

        var exception = Assert.ThrowsAsync<ExecutionBudgetExceededException>(async () =>
            await InvokeAsync(client, new ExecutionBudget(MaxToolCalls: int.MaxValue), [tool], resume, streaming));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Kind, Is.EqualTo(ExecutionBudgetKind.ToolCalls));
            Assert.That(exception.Limit, Is.EqualTo(int.MaxValue));
            Assert.That(exception.Observed, Is.EqualTo((double)int.MaxValue + 1));
            Assert.That(tool.Invocations, Is.Zero);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Tool_call_budget_preserves_exact_limit_and_ordinary_batch_semantics(bool streaming)
    {
        var tool = new CountingTool("work");
        var client = new QueueChatClient(
            _ => ToolCallResponse("call-1", "work"),
            _ => TextResponse("done"));

        var result = await InvokeAsync(client, new ExecutionBudget(MaxToolCalls: 1), [tool], resume: null, streaming);

        Assert.Multiple(() =>
        {
            Assert.That(tool.Invocations, Is.EqualTo(1));
            Assert.That(result.Output.Last().Content, Does.Contain("done"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Token_budget_saturates_cumulative_counts_instead_of_overflowing(bool streaming)
    {
        var client = new QueueChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))
        {
            Usage = new UsageDetails { InputTokenCount = long.MaxValue, OutputTokenCount = 1 },
        });

        var exception = Assert.ThrowsAsync<ExecutionBudgetExceededException>(async () =>
            await InvokeAsync(client, new ExecutionBudget(MaxTotalTokens: 100), [], resume: null, streaming));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Kind, Is.EqualTo(ExecutionBudgetKind.Tokens));
            Assert.That(exception.Observed, Is.GreaterThan(100));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Token_budget_accumulates_across_rounds_and_allows_the_exact_limit(bool streaming)
    {
        var tool = new CountingTool("work");
        var client = new QueueChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call-1", "work", new Dictionary<string, object?>())]))
            {
                Usage = new UsageDetails { InputTokenCount = 40, OutputTokenCount = 10 },
            },
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))
            {
                Usage = new UsageDetails { InputTokenCount = 30, OutputTokenCount = 20 },
            });

        var result = await InvokeAsync(client, new ExecutionBudget(MaxTotalTokens: 100), [tool], resume: null, streaming);

        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Last().Content, Does.Contain("done"));
            Assert.That(result.Telemetry.PromptTokens, Is.EqualTo(70));
            Assert.That(result.Telemetry.CompletionTokens, Is.EqualTo(30));
            Assert.That(result.Telemetry.TotalTokens, Is.EqualTo(100));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Token_budget_rejects_one_token_over_the_cumulative_limit(bool streaming)
    {
        var tool = new CountingTool("work");
        var client = new QueueChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call-1", "work", new Dictionary<string, object?>())]))
            {
                Usage = new UsageDetails { InputTokenCount = 40, OutputTokenCount = 10 },
            },
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))
            {
                Usage = new UsageDetails { InputTokenCount = 30, OutputTokenCount = 21 },
            });

        var exception = Assert.ThrowsAsync<ExecutionBudgetExceededException>(async () =>
            await InvokeAsync(client, new ExecutionBudget(MaxTotalTokens: 100), [tool], resume: null, streaming));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Kind, Is.EqualTo(ExecutionBudgetKind.Tokens));
            Assert.That(exception.Observed, Is.EqualTo(101));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Missing_usage_is_not_fabricated_for_telemetry_or_budget(bool streaming)
    {
        var client = new QueueChatClient(_ => TextResponse("done"));
        var result = await InvokeAsync(
            client,
            new ExecutionBudget(MaxTotalTokens: 100),
            [],
            resume: null,
            streaming);

        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Last().Content, Does.Contain("done"));
            Assert.That(result.Telemetry.PromptTokens, Is.Null);
            Assert.That(result.Telemetry.CompletionTokens, Is.Null);
            Assert.That(result.Telemetry.TotalTokens, Is.Null);
        });
    }

    [TestCase(false, true)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(true, false)]
    public async Task Invalid_provider_usage_fails_explicitly_before_aggregation(bool streaming, bool negativeInput)
    {
        var client = new QueueChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))
        {
            Usage = new UsageDetails
            {
                InputTokenCount = negativeInput ? -5 : 10,
                OutputTokenCount = negativeInput ? 5 : -1,
            },
        });

        var exception = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await InvokeAsync(client, new ExecutionBudget(MaxTotalTokens: 100), [], resume: null, streaming));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Message, Does.Contain("invalid usage metadata"));
            Assert.That(exception.Message, Does.Contain(negativeInput ? "InputTokenCount" : "OutputTokenCount"));
            Assert.That(exception.Message, Does.Contain("non-negative"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Negative_unused_usage_metadata_does_not_fail_accounting(bool streaming)
    {
        var client = new QueueChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))
        {
            Usage = new UsageDetails
            {
                InputTokenCount = 60,
                OutputTokenCount = 40,
                TotalTokenCount = -1,
                CachedInputTokenCount = -2,
                ReasoningTokenCount = -3,
                AdditionalCounts = new AdditionalPropertiesDictionary<long>
                {
                    ["provider_custom"] = -9,
                },
            },
        });

        var result = await InvokeAsync(
            client,
            new ExecutionBudget(MaxTotalTokens: 100),
            [],
            resume: null,
            streaming);

        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Last().Content, Does.Contain("done"));
            Assert.That(result.Telemetry.PromptTokens, Is.EqualTo(60));
            Assert.That(result.Telemetry.CompletionTokens, Is.EqualTo(40));
            Assert.That(result.Telemetry.TotalTokens, Is.EqualTo(100));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Invalid_later_usage_does_not_reduce_already_recorded_valid_usage(bool streaming)
    {
        var tool = new CountingTool("work");
        var client = new QueueChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call-1", "work", new Dictionary<string, object?>())]))
            {
                Usage = new UsageDetails { InputTokenCount = 40, OutputTokenCount = 10 },
            },
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))
            {
                Usage = new UsageDetails { InputTokenCount = -100, OutputTokenCount = -5 },
            });

        var exception = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await InvokeAsync(client, new ExecutionBudget(MaxTotalTokens: 100), [tool], resume: null, streaming));

        Assert.That(exception!.Message, Does.Contain("invalid usage metadata"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Negative_input_and_output_usage_each_fail_before_aggregation(bool streaming)
    {
        foreach (var usage in new[]
        {
            new UsageDetails { InputTokenCount = -1, OutputTokenCount = 5 },
            new UsageDetails { InputTokenCount = 5, OutputTokenCount = -1 },
        })
        {
            var client = new QueueChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))
            {
                Usage = usage,
            });

            var exception = Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await InvokeAsync(client, new ExecutionBudget(MaxTotalTokens: 100), [], resume: null, streaming));

            Assert.That(exception!.Message, Does.Contain("invalid usage metadata"));
        }
    }

    private static async Task<AgentTurnResult> InvokeAsync(
        IChatClient client,
        ExecutionBudget budget,
        ITool[] tools,
        TurnResumeState? resume,
        bool streaming)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var runtime = new ChatClientRuntime(
            client,
            Options.Create(new ChatClientRuntimeOptions { DefaultExecutionBudget = budget }));
        var definition = new AgentDefinition("budget-agent", [new ToolsFeature(tools)]);
        await using var session = await new DefaultAgentSessionFactory(runtime, services)
            .CreateSessionAsync("session-1", definition);
        AgentMessage[] input = [AgentMessage.FromText("user", "go")];
        void Configure(AgentTurnContext context)
        {
            if (resume is not null)
                context.Capabilities.Set(resume);
        }

        if (streaming)
        {
            var chunks = new List<AgentTurnResult>();
            await foreach (var chunk in session.InvokeStreamingAsync(input, Configure))
                chunks.Add(chunk);
            return AgentOutputAccumulator.Fold(chunks)
                ?? new AgentTurnResult(Array.Empty<AgentMessage>(), new AgentTurnTelemetry(TimeSpan.Zero));
        }

        return await session.InvokeAsync(input, Configure);
    }

    private static ChatResponse ToolCallResponse(string callId, string toolName)
        => new(new ChatMessage(
            ChatRole.Assistant,
            [new FunctionCallContent(callId, toolName, new Dictionary<string, object?>())]));

    private static ChatResponse TextResponse(string text)
        => new(new ChatMessage(ChatRole.Assistant, text));

    private sealed class CountingTool(string name) : ITool
    {
        private int _invocations;

        public string Name => name;

        public string? Description => "Test tool.";

        public int Invocations => Volatile.Read(ref _invocations);

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _invocations);
            return ValueTask.FromResult("tool-result");
        }
    }

    private sealed class QueueChatClient(params Func<IEnumerable<ChatMessage>, ChatResponse>[] handlers) : IChatClient
    {
        private int _index;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_index >= handlers.Length)
                throw new InvalidOperationException("No scripted response remains.");
            return Task.FromResult(handlers[_index++](messages));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            foreach (var message in response.Messages)
            {
                foreach (var content in message.Contents)
                {
                    yield return content switch
                    {
                        FunctionCallContent call => new ChatResponseUpdate(ChatRole.Assistant, [call]),
                        TextContent text => new ChatResponseUpdate(ChatRole.Assistant, text.Text),
                        _ => new ChatResponseUpdate(ChatRole.Assistant, " "),
                    };
                }
            }

            if (response.Usage is not null)
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(response.Usage)]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
