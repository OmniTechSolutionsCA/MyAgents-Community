using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0016: tool output is bounded in the turn transcript, before the next provider request and before the checkpoint
/// is written. Every assertion here is deterministic; no provider is involved.
/// </summary>
[TestFixture]
public sealed class ToolOutputBudgetTests
{
    private const int Cap = 4_000;

    [Test]
    public async Task Budget_off_passes_a_large_result_through_verbatim()
    {
        var payload = new string('A', 200_000);
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCall("call-1", "big"));
        client.EnqueueResponse(Text("done"));

        var result = await InvokeAsync(client, new BigTool(payload), budget: null);

        Assert.Multiple(() =>
        {
            Assert.That(ToolResults(client.Requests[1]).Single().Payload, Is.EqualTo(payload));
            Assert.That(result.Telemetry.ToolOutputCharsElided, Is.Zero);
        });
    }

    [Test]
    public async Task Small_results_are_untouched_and_report_zero_elided_characters()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCall("call-1", "big"));
        client.EnqueueResponse(Text("done"));

        var result = await InvokeAsync(client, new BigTool("small"), new ToolOutputBudget());

        Assert.Multiple(() =>
        {
            Assert.That(ToolResults(client.Requests[1]).Single().Payload, Is.EqualTo("small"));
            Assert.That(result.Telemetry.ToolOutputCharsElided, Is.Zero);
        });
    }

    [Test]
    public async Task One_oversized_result_is_truncated_and_keeps_its_call_id()
    {
        var payload = new string('A', 200_000);
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCall("call-1", "big"));
        client.EnqueueResponse(Text("done"));

        var result = await InvokeAsync(client, new BigTool(payload), new ToolOutputBudget { MaxResultCharacters = Cap });

        var reduced = ToolResults(client.Requests[1]).Single();
        Assert.Multiple(() =>
        {
            Assert.That(reduced.CallId, Is.EqualTo("call-1"));
            Assert.That(reduced.Payload, Does.Contain(payload[..Cap]));
            Assert.That(reduced.Payload, Does.Contain("\"originalChars\":200000"));
            Assert.That(reduced.Payload.Length, Is.LessThan(Cap + 200));
            Assert.That(result.Telemetry.ToolOutputCharsElided, Is.EqualTo(200_000 - Cap));
        });
    }

    [Test]
    public async Task Older_results_are_reduced_while_recent_ones_stay_intact()
    {
        var payload = new string('A', 3_000);
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCall("call-1", "big"));
        client.EnqueueResponse(ToolCall("call-2", "big"));
        client.EnqueueResponse(ToolCall("call-3", "big"));
        client.EnqueueResponse(Text("done"));

        await InvokeAsync(client, new BigTool(payload),
            new ToolOutputBudget { KeepRecentResults = 2, MaxResultCharacters = Cap });

        var afterFirstRound = ToolResults(client.Requests[1]);
        var afterThirdRound = ToolResults(client.Requests[3]);
        Assert.Multiple(() =>
        {
            Assert.That(afterFirstRound.Single().Payload, Is.EqualTo(payload),
                "A result inside the keep window and under the cap must not be reduced.");
            Assert.That(afterThirdRound.Select(static r => r.CallId), Is.EqualTo(new[] { "call-1", "call-2", "call-3" }));
            Assert.That(afterThirdRound[0].Payload, Does.Contain("\"originalChars\":3000"),
                "The oldest result is older than the keep window, so it is reduced even though it is under the cap.");
            Assert.That(afterThirdRound[0].Payload.Length, Is.LessThan(Cap + 200));
            Assert.That(afterThirdRound[1].Payload, Is.EqualTo(payload));
            Assert.That(afterThirdRound[2].Payload, Is.EqualTo(payload));
        });
    }

    [Test]
    public async Task Every_remaining_result_still_answers_a_call()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCall("call-1", "big"));
        client.EnqueueResponse(ToolCall("call-2", "big"));
        client.EnqueueResponse(ToolCall("call-3", "big"));
        client.EnqueueResponse(Text("done"));

        await InvokeAsync(client, new BigTool(new string('A', 20_000)),
            new ToolOutputBudget { KeepRecentResults = 1, MaxResultCharacters = Cap });

        var request = client.Requests[3];
        var callIds = request
            .SelectMany(static message => message.Contents.OfType<FunctionCallContent>())
            .Select(static call => call.CallId)
            .ToHashSet(StringComparer.Ordinal);
        var resultIds = request
            .SelectMany(static message => message.Contents.OfType<FunctionResultContent>())
            .Select(static result => result.CallId)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(resultIds, Is.EquivalentTo(callIds));
            Assert.That(resultIds.All(id => !string.IsNullOrEmpty(id)), Is.True);
            Assert.That(request.Count(static message => message.Role == ChatRole.Tool), Is.EqualTo(3),
                "Reduction must not remove tool messages.");
        });
    }

    [Test]
    public async Task The_checkpoint_is_written_reduced()
    {
        var sink = new RecordingCheckpointSink();
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCall("call-1", "big"));
        client.EnqueueResponse(ToolCall("call-2", "big"));
        client.EnqueueResponse(Text("done"));

        await InvokeAsync(client, new BigTool(new string('B', 3_000)),
            new ToolOutputBudget { KeepRecentResults = 1, MaxResultCharacters = Cap }, sink);

        // The first checkpoint of a round is the RFC 0013 journal flush, written before the tools run, so only
        // checkpoints that already carry a result can show what was persisted.
        var recorded = sink.Checkpoints
            .Select(static checkpoint => checkpoint.Transcript.SelectMany(static message => message.ToolResults ?? []).ToList())
            .Where(static results => results.Count > 0)
            .ToList();
        var firstRound = recorded[0].Single();
        var lastRound = recorded[^1].First();

        Assert.Multiple(() =>
        {
            Assert.That(firstRound.ResultText, Is.Not.Null.And.Length.EqualTo(3_000));
            Assert.That(lastRound.ResultText, Does.Contain("\"originalChars\":3000"),
                "The older result must already be reduced when the checkpoint is written.");
            Assert.That(lastRound.ResultText!.Length, Is.LessThan(Cap + 200));
        });
    }

    [Test]
    public async Task A_streamed_turn_applies_the_same_bound()
    {
        var payload = new string('C', 100_000);
        var client = new StreamingQueuedChatClient();
        client.EnqueueResponse(ToolCall("call-1", "big"));
        client.EnqueueResponse(Text("done"));

        await foreach (var _ in StreamAsync(client, new BigTool(payload), new ToolOutputBudget { MaxResultCharacters = Cap }))
        {
        }

        var reduced = ToolResults(client.Requests[1]).Single();
        Assert.Multiple(() =>
        {
            Assert.That(reduced.CallId, Is.EqualTo("call-1"));
            Assert.That(reduced.Payload, Does.Contain("\"originalChars\":100000"));
            Assert.That(reduced.Payload.Length, Is.LessThan(Cap + 200));
        });
    }

    [Test]
    public void A_reducer_that_throws_fails_the_turn()
    {
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCall("call-1", "big"));
        client.EnqueueResponse(Text("done"));

        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await InvokeAsync(client, new BigTool(new string('A', 20_000)),
                new ToolOutputBudget { MaxResultCharacters = 10, Reducer = new ThrowingReducer() }));
    }

    [TestCase(0)]
    [TestCase(-5)]
    public void MaxResultCharacters_below_one_is_rejected(int value)
        => Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ChatClientRuntime(new QueuedChatClient(),
                Options.Create(new ChatClientRuntimeOptions
                {
                    ToolOutputBudget = new ToolOutputBudget { MaxResultCharacters = value },
                })));

    [TestCase(-1)]
    public void KeepRecentResults_below_zero_is_rejected(int value)
        => Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ChatClientRuntime(new QueuedChatClient(),
                Options.Create(new ChatClientRuntimeOptions
                {
                    ToolOutputBudget = new ToolOutputBudget { KeepRecentResults = value },
                })));

    private static async Task<AgentTurnResult> InvokeAsync(
        IChatClient client,
        ITool tool,
        ToolOutputBudget? budget,
        ITurnCheckpointSink? checkpointSink = null)
    {
        await using var session = CreateSession(client, tool, budget, checkpointSink);
        return await session.InvokeAsync([AgentMessage.FromText("user", "go")],
            context =>
            {
                if (checkpointSink is not null)
                    context.Capabilities.Set(checkpointSink);
            });
    }

    private static async IAsyncEnumerable<AgentTurnResult> StreamAsync(
        IChatClient client,
        ITool tool,
        ToolOutputBudget budget,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var session = CreateSession(client, tool, budget, checkpointSink: null);
        await foreach (var chunk in session.InvokeStreamingAsync([AgentMessage.FromText("user", "go")], cancellationToken))
            yield return chunk;
    }

    private static IAgentSession CreateSession(
        IChatClient client,
        ITool tool,
        ToolOutputBudget? budget,
        ITurnCheckpointSink? checkpointSink)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var runtime = new ChatClientRuntime(client,
            Options.Create(new ChatClientRuntimeOptions { ToolOutputBudget = budget }));
        return new DefaultAgentSessionFactory(runtime, services).CreateSession(
            "tool-output-budget",
            new AgentDefinition("agent", [new StaticToolFeature(tool)]));
    }

    private static ChatResponse ToolCall(string callId, string toolName)
        => new(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent(callId, toolName, new Dictionary<string, object?>())]));

    private static ChatResponse Text(string text)
        => new(new ChatMessage(ChatRole.Assistant, [new TextContent(text)]));

    private static List<(string CallId, string Payload)> ToolResults(IReadOnlyList<ChatMessage> request)
        => request
            .SelectMany(static message => message.Contents.OfType<FunctionResultContent>())
            .Select(static result => (result.CallId ?? string.Empty, result.Result?.ToString() ?? string.Empty))
            .ToList();

    private sealed class StaticToolFeature(ITool tool) : IAgentFeature
    {
        public void Contribute(AgentAssembly assembly) => assembly.Tools.Add(tool);
    }

    private sealed class BigTool(string payload) : ITool
    {
        public string Name => "big";
        public string? Description => "Returns a fixed, possibly large payload.";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(payload);
    }

    private sealed class ThrowingReducer : IToolOutputReducer
    {
        public ValueTask<string> ReduceAsync(ToolOutputReduction reduction, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Reducer is not configured.");
    }

    private sealed class RecordingCheckpointSink : ITurnCheckpointSink
    {
        public List<AgentTurnCheckpoint> Checkpoints { get; } = [];

        public ValueTask SaveAsync(AgentTurnCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            Checkpoints.Add(checkpoint);
            return ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task Already_reduced_results_are_not_re_reduced_on_subsequent_rounds()
    {
        var client = new QueuedChatClient();
        // Round 1: oversized (reduced immediately)
        // Round 2, 3, 4: small results (pushing earlier results past KeepRecentResults = 1)
        client.EnqueueResponse(ToolCall("call-1", "big"));
        client.EnqueueResponse(ToolCall("call-2", "small"));
        client.EnqueueResponse(ToolCall("call-3", "small"));
        client.EnqueueResponse(ToolCall("call-4", "small"));
        client.EnqueueResponse(Text("done"));

        var invocations = new Dictionary<string, int>(StringComparer.Ordinal);
        var countingReducer = new CountingReducer(invocations);
        var budget = new ToolOutputBudget
        {
            KeepRecentResults = 1,
            MaxResultCharacters = 50,
            Reducer = countingReducer
        };

        var bigTool = new BigTool(new string('X', 200));
        var smallTool = new NamedTool("small", "ok");
        var services = new ServiceCollection().BuildServiceProvider();
        await using var _ = services;
        var runtime = new ChatClientRuntime(
            client,
            Options.Create(new ChatClientRuntimeOptions { ToolOutputBudget = budget }));
        await using var session = new DefaultAgentSessionFactory(runtime, services).CreateSession(
            "tool-output-budget",
            new AgentDefinition("agent", [new StaticToolFeature(bigTool), new StaticToolFeature(smallTool)]));

        var result = await session.InvokeAsync([AgentMessage.FromText("user", "go")]);

        Assert.Multiple(() =>
        {
            Assert.That(invocations["call-1"], Is.EqualTo(1), "Oversized call-1 must be reduced once.");
            Assert.That(invocations["call-2"], Is.EqualTo(1), "Aged call-2 must be reduced once.");
            Assert.That(invocations["call-3"], Is.EqualTo(1), "Aged call-3 must be reduced once.");
            Assert.That(invocations.ContainsKey("call-4"), Is.False, "Most recent call-4 stays inside KeepRecentResults.");
            Assert.That(result.Telemetry.ToolOutputCharsElided, Is.EqualTo(150));
        });
    }

    private sealed class CountingReducer(Dictionary<string, int> counts) : IToolOutputReducer
    {
        public ValueTask<string> ReduceAsync(ToolOutputReduction reduction, CancellationToken cancellationToken = default)
        {
            counts[reduction.CallId] = counts.GetValueOrDefault(reduction.CallId) + 1;
            // Intentionally return a string longer than MaxResultCharacters (50) to prove re-reduction does not trigger.
            return ValueTask.FromResult($"{{\"reduced\":\"{reduction.CallId}\",\"padding\":\"{new string('P', 80)}\"}}");
        }
    }

    private sealed class NamedTool(string name, string output) : ITool
    {
        public string Name { get; } = name;
        public string? Description => Name;
        public ValueTask<string> InvokeAsync(string argumentsJson, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(output);
    }

    private class QueuedChatClient : IChatClient
    {
        private readonly Queue<ChatResponse> _responses = new();

        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public void EnqueueResponse(ChatResponse response) => _responses.Enqueue(response);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToArray());
            if (_responses.Count == 0)
                throw new InvalidOperationException("No fake chat response is queued.");
            return Task.FromResult(_responses.Dequeue());
        }

        public virtual async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToArray());
            if (_responses.Count == 0)
                throw new InvalidOperationException("No fake chat response is queued.");
            var response = _responses.Dequeue();
            foreach (var message in response.Messages)
                yield return new ChatResponseUpdate(message.Role, message.Contents);
            await Task.CompletedTask;
        }

        public void Dispose() { }
    }

    private sealed class StreamingQueuedChatClient : QueuedChatClient;
}
