using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Runtime.Chat;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class StructuredOutputFailureTests
{
    private sealed record StructuredReply(string Answer, int Score);

    [Test]
    public async Task Schema_enforcement_failure_discards_failed_assistant_message_and_retries()
    {
        var agent = new SignalingAgent(
            context =>
            {
                context.Capabilities.Set(new StructuredOutputProviderSignal(
                    FinishReason: "schema_enforcement_failed"));
                return Result(string.Empty, promptTokens: 10, completionTokens: 2);
            },
            _ => Result("{\"Answer\":\"ok\",\"Score\":3}", promptTokens: 12, completionTokens: 5));
        var context = CreateContext(agent);
        var pipeline = CreatePipeline();

        var result = await pipeline.InvokeAsync(agent, context);

        Assert.Multiple(() =>
        {
            Assert.That(agent.InvocationCount, Is.EqualTo(2));
            Assert.That(result.Output.Last().Content, Does.Contain("\"Score\":3"));
            Assert.That(result.Telemetry.PromptTokens, Is.EqualTo(22));
            Assert.That(result.Telemetry.CompletionTokens, Is.EqualTo(7));
            var retryMessages = agent.ReceivedContexts[1].Messages;
            Assert.That(retryMessages.Any(message => message.Role == "assistant"), Is.False,
                "failed schema_enforcement_failed output must not be kept in retry history");
            Assert.That(retryMessages.Last().Content, Does.Contain("schema_enforcement_failed"));
            Assert.That(context.Capabilities.TryGet<StructuredOutputExecutionSummary>(out var summary), Is.True);
            Assert.That(summary!.Attempts, Is.EqualTo(2));
            Assert.That(summary.Failures, Is.EqualTo(new[] { StructuredOutputFailureKind.SchemaEnforcementFailed }));
        });
    }

    [Test]
    public async Task Truncated_provider_response_is_normalized_and_fails_after_retries_with_aggregated_usage()
    {
        var agent = new SignalingAgent(
            context =>
            {
                context.Capabilities.Set(new StructuredOutputProviderSignal(FinishReason: "length"));
                return Result("{\"Answer\":\"cut", promptTokens: 10, completionTokens: 5);
            },
            context =>
            {
                context.Capabilities.Set(new StructuredOutputProviderSignal(StopReason: "max_tokens"));
                return Result("{\"Answer\":\"cut", promptTokens: 11, completionTokens: 6);
            });
        var context = CreateContext(agent);
        var pipeline = CreatePipeline(maxValidationRetries: 1);

        var exception = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await pipeline.InvokeAsync(agent, context));

        Assert.Multiple(() =>
        {
            Assert.That(agent.InvocationCount, Is.EqualTo(2), "no extra invocation after the final retry");
            Assert.That(exception!.Message, Does.Contain("failed to produce valid JSON"));
            Assert.That(exception.Message, Does.Contain("truncated"));
            Assert.That(exception.Data["StructuredOutputFailureKind"], Is.EqualTo("truncated"));
            Assert.That(exception.Data["Attempts"], Is.EqualTo(2));
            Assert.That(exception.Data["PromptTokens"], Is.EqualTo(21));
            Assert.That(exception.Data["CompletionTokens"], Is.EqualTo(11));
            Assert.That(context.Capabilities.TryGet<StructuredOutputExecutionSummary>(out var summary), Is.True);
            Assert.That(summary!.Failures, Is.EqualTo(new[]
            {
                StructuredOutputFailureKind.Truncated,
                StructuredOutputFailureKind.Truncated,
            }));
        });
    }

    [Test]
    public async Task Runtime_propagates_openai_length_finish_reason_to_structured_output_middleware()
    {
        var client = new ScriptedChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"Answer\":\"cut"))
            {
                FinishReason = ChatFinishReason.Length,
                Usage = new UsageDetails { InputTokenCount = 8, OutputTokenCount = 4 },
            },
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"Answer\":\"done\",\"Score\":9}"))
            {
                FinishReason = ChatFinishReason.Stop,
                Usage = new UsageDetails { InputTokenCount = 9, OutputTokenCount = 5 },
            });
        using var services = new ServiceCollection().BuildServiceProvider();
        var runtime = new ChatClientRuntime(client, Options.Create(new ChatClientRuntimeOptions()));
        var definition = new AgentDefinition("structured-agent", [new StructuredOutputFeature<StructuredReply>(maxValidationRetries: 1)]);
        await using var session = await new DefaultAgentSessionFactory(runtime, services)
            .CreateSessionAsync("structured-runtime", definition);

        var result = await session.InvokeAsync([AgentMessage.FromText("user", "reply")]);

        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Last().Content, Does.Contain("\"Score\":9"));
            Assert.That(result.Telemetry.PromptTokens, Is.EqualTo(17));
            Assert.That(result.Telemetry.CompletionTokens, Is.EqualTo(9));
            Assert.That(client.Requests, Has.Count.EqualTo(2));
            Assert.That(client.Requests[1].Any(message => message.Role == ChatRole.Assistant), Is.False,
                "truncated provider output must be discarded from the retry request");
            Assert.That(client.Requests[1].Last().Text, Does.Contain("truncated"));
        });
    }

    [Test]
    public async Task Runtime_propagates_schema_enforcement_failure_from_response_additional_properties()
    {
        var client = new ScriptedChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty))
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    ["stop_reason"] = "schema_enforcement_failed",
                },
            },
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"Answer\":\"kept\",\"Score\":4}")));
        using var services = new ServiceCollection().BuildServiceProvider();
        var runtime = new ChatClientRuntime(client, Options.Create(new ChatClientRuntimeOptions()));
        var definition = new AgentDefinition("structured-agent", [new StructuredOutputFeature<StructuredReply>(maxValidationRetries: 1)]);
        await using var session = await new DefaultAgentSessionFactory(runtime, services)
            .CreateSessionAsync("structured-properties", definition);

        var result = await session.InvokeAsync([AgentMessage.FromText("user", "reply")]);

        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Last().Content, Does.Contain("kept"));
            Assert.That(client.Requests, Has.Count.EqualTo(2));
            Assert.That(client.Requests[1].Any(message => message.Role == ChatRole.Assistant), Is.False);
            Assert.That(client.Requests[1].Last().Text, Does.Contain("schema_enforcement_failed"));
        });
    }

    [Test]
    public async Task Bedrock_http_400_and_stream_errors_are_normalized_to_typed_provider_failures()
    {
        var bedrockContext = CreateContext(new SignalingAgent());
        var bedrockException = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CreatePipeline(maxValidationRetries: 0).InvokeAsync(
                new SignalingAgent(_ => throw new HttpRequestException(
                    "Bedrock rejected the strict response format",
                    inner: null,
                    statusCode: HttpStatusCode.BadRequest)),
                bedrockContext));

        var streamContext = CreateContext(new SignalingAgent());
        var streamException = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CreatePipeline(maxValidationRetries: 0).InvokeAsync(
                new SignalingAgent(_ => throw new IOException("The provider stream was reset")),
                streamContext));

        Assert.Multiple(() =>
        {
            Assert.That(bedrockException!.Message, Does.Contain("provider_rejected"));
            Assert.That(bedrockException.Message, Does.Contain("Bedrock rejected"));
            Assert.That(bedrockException.InnerException, Is.InstanceOf<HttpRequestException>());
            Assert.That(bedrockException.Data["StructuredOutputFailureKind"], Is.EqualTo("provider_rejected"));
            Assert.That(streamException!.Message, Does.Contain("provider_stream_error"));
            Assert.That(streamException.Message, Does.Contain("provider stream failed"));
            Assert.That(streamException.Data["StructuredOutputFailureKind"], Is.EqualTo("provider_stream_error"));
        });
    }

    [Test]
    public async Task Provider_refusal_is_normalized_and_retries_without_untrusted_assistant_history()
    {
        var agent = new SignalingAgent(
            context =>
            {
                context.Capabilities.Set(new StructuredOutputProviderSignal(FinishReason: "refusal"));
                return Result("I cannot comply with that request.");
            },
            context =>
            {
                context.Capabilities.Set(new StructuredOutputProviderSignal(FinishReason: "content_filter"));
                return Result("Blocked by filter.");
            });
        var context = CreateContext(agent);

        var exception = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CreatePipeline(maxValidationRetries: 1).InvokeAsync(agent, context));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Data["StructuredOutputFailureKind"], Is.EqualTo("refusal"));
            Assert.That(agent.InvocationCount, Is.EqualTo(2));
            foreach (var received in agent.ReceivedContexts.Skip(1))
            {
                Assert.That(received.Messages.Any(message => message.Role == "assistant"), Is.False,
                    "refused output must be discarded from retry history");
            }
            Assert.That(agent.ReceivedContexts[1].Messages.Last().Content, Does.Contain("refusal"));
        });
    }

    [Test]
    public async Task Omitted_strict_tool_call_is_normalized_to_schema_enforcement_failure()
    {
        var agent = new SignalingAgent(context =>
        {
            context.Capabilities.Set(new StructuredOutputProviderSignal(FinishReason: "tool_calls"));
            return Result(string.Empty);
        });
        var context = CreateContext(agent);

        var exception = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CreatePipeline(maxValidationRetries: 0).InvokeAsync(agent, context));

        Assert.That(exception!.Data["StructuredOutputFailureKind"], Is.EqualTo("schema_enforcement_failed"));
    }

    [Test]
    public async Task Empty_and_null_output_fail_explicitly_without_extra_agent_call()
    {
        var emptyAgent = new SignalingAgent(_ => Result(string.Empty));
        var emptyContext = CreateContext(emptyAgent);

        var emptyException = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CreatePipeline(maxValidationRetries: 0).InvokeAsync(emptyAgent, emptyContext));

        var nullAgent = new SignalingAgent(_ => Result("null"), _ => Result("null"));
        var nullContext = CreateContext(nullAgent);

        var nullException = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CreatePipeline(maxValidationRetries: 1).InvokeAsync(nullAgent, nullContext));

        Assert.Multiple(() =>
        {
            Assert.That(emptyAgent.InvocationCount, Is.EqualTo(1), "empty final response must not invoke next again");
            Assert.That(emptyException!.Data["StructuredOutputFailureKind"], Is.EqualTo("empty_output"));
            Assert.That(nullAgent.InvocationCount, Is.EqualTo(2), "null final response must stop after retries");
            Assert.That(nullException!.Data["StructuredOutputFailureKind"], Is.EqualTo("json_mismatch"));
            Assert.That(nullException.Message, Does.Contain("deserialized to null"));
            Assert.That(nullException.Message, Does.Contain("failed to produce valid JSON"));
        });
    }

    [Test]
    public async Task Json_mismatch_keeps_assistant_output_in_retry_history()
    {
        var agent = new SignalingAgent(
            _ => Result("not json"),
            _ => Result("{\"Answer\":\"fixed\",\"Score\":1}"));
        var context = CreateContext(agent);

        var result = await CreatePipeline().InvokeAsync(agent, context);

        Assert.Multiple(() =>
        {
            Assert.That(result.Output.Last().Content, Does.Contain("fixed"));
            Assert.That(agent.ReceivedContexts[1].Messages.Any(message =>
                message.Role == "assistant" && message.Content == "not json"), Is.True,
                "local JSON mismatches keep the assistant output so the model can correct it");
            Assert.That(agent.ReceivedContexts[1].Messages.Last().Content, Does.Contain("JSON output was invalid"));
        });
    }

    [Test]
    public async Task Telemetry_aggregates_duration_tool_calls_tokens_and_elided_output_across_attempts()
    {
        var agent = new SignalingAgent(
            _ => new AgentTurnResult(
                [new AgentMessage("assistant", "bad json")],
                new AgentTurnTelemetry(
                    TimeSpan.FromSeconds(1),
                    ToolCalls: 2,
                    PromptTokens: 10,
                    CompletionTokens: 5,
                    ModelId: "model-a")
                {
                    ToolOutputCharsElided = 3,
                }),
            _ => new AgentTurnResult(
                [new AgentMessage("assistant", "{\"Answer\":\"ok\",\"Score\":2}")],
                new AgentTurnTelemetry(
                    TimeSpan.FromSeconds(2),
                    ToolCalls: 1,
                    PromptTokens: 20,
                    CompletionTokens: 7,
                    ModelId: "model-b")
                {
                    ToolOutputCharsElided = 4,
                }));
        var context = CreateContext(agent);

        var result = await CreatePipeline().InvokeAsync(agent, context);

        Assert.Multiple(() =>
        {
            Assert.That(result.Telemetry.TurnDuration, Is.EqualTo(TimeSpan.FromSeconds(3)));
            Assert.That(result.Telemetry.ToolCalls, Is.EqualTo(3));
            Assert.That(result.Telemetry.PromptTokens, Is.EqualTo(30));
            Assert.That(result.Telemetry.CompletionTokens, Is.EqualTo(12));
            Assert.That(result.Telemetry.TotalTokens, Is.EqualTo(42));
            Assert.That(result.Telemetry.ModelId, Is.EqualTo("model-b"));
            Assert.That(result.Telemetry.ToolOutputCharsElided, Is.EqualTo(7));
        });
    }

    [Test]
    public async Task Streaming_validates_structured_output_retries_and_aggregates_telemetry()
    {
        var agent = new SignalingAgent(
            context =>
            {
                context.Capabilities.Set(new StructuredOutputProviderSignal(
                    FinishReason: "schema_enforcement_failed"));
                return Result(string.Empty, promptTokens: 4, completionTokens: 1);
            },
            _ => Result("{\"Answer\":\"streamed\",\"Score\":5}", promptTokens: 6, completionTokens: 2));
        var context = CreateContext(agent);
        var chunks = new List<AgentTurnResult>();

        await foreach (var chunk in CreatePipeline().InvokeStreamingAsync(agent, context))
            chunks.Add(chunk);

        Assert.Multiple(() =>
        {
            Assert.That(chunks, Has.Count.EqualTo(1));
            Assert.That(chunks[0].Output.Last().Content, Does.Contain("streamed"));
            Assert.That(chunks[0].Telemetry.PromptTokens, Is.EqualTo(10));
            Assert.That(chunks[0].Telemetry.CompletionTokens, Is.EqualTo(3));
            Assert.That(agent.InvocationCount, Is.EqualTo(2));
            Assert.That(agent.ReceivedContexts[1].Messages.Any(message => message.Role == "assistant"), Is.False);
        });
    }

    private static AgentPipeline CreatePipeline(int maxValidationRetries = 2)
    {
        var assembly = new AgentAssembly();
        new StructuredOutputFeature<StructuredReply>(maxValidationRetries).Contribute(assembly);
        return assembly.Pipeline.Build();
    }

    private static AgentTurnContext CreateContext(IAgent agent)
    {
        _ = agent;
        using var provider = new ServiceCollection().BuildServiceProvider();
        return new AgentTurnContext(
            "structured-session",
            [AgentMessage.FromText("user", "respond with the schema")],
            new AgentTurnServices(provider));
    }

    private static AgentTurnResult Result(
        string content,
        int? promptTokens = null,
        int? completionTokens = null)
        => new(
            [new AgentMessage("assistant", content)],
            new AgentTurnTelemetry(
                TimeSpan.Zero,
                PromptTokens: promptTokens,
                CompletionTokens: completionTokens));

    private sealed class SignalingAgent(params Func<AgentTurnContext, AgentTurnResult>[] handlers) : IAgent
    {
        private int _index;

        public List<AgentTurnContext> ReceivedContexts { get; } = [];

        public int InvocationCount => ReceivedContexts.Count;

        public ValueTask<AgentTurnResult> InvokeAsync(
            AgentTurnContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReceivedContexts.Add(context);
            if (_index >= handlers.Length)
                throw new InvalidOperationException("No scripted response remains.");

            return ValueTask.FromResult(handlers[_index++](context));
        }

        public async IAsyncEnumerable<AgentTurnResult> InvokeStreamingAsync(
            AgentTurnContext context,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return await InvokeAsync(context, cancellationToken).ConfigureAwait(false);
        }

        public void Dispose()
        {
        }
    }

    private sealed class ScriptedChatClient(params Func<IEnumerable<ChatMessage>, ChatResponse>[] handlers) : IChatClient
    {
        private int _index;

        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public ChatClientMetadata Metadata => new("structured-test-client");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = messages.ToArray();
            Requests.Add(request);
            if (_index >= handlers.Length)
                throw new InvalidOperationException("No scripted chat response remains.");
            return Task.FromResult(handlers[_index++](request));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            foreach (var message in response.Messages)
                yield return new ChatResponseUpdate(message.Role, message.Contents);
        }

        public void Dispose()
        {
        }
    }
}
