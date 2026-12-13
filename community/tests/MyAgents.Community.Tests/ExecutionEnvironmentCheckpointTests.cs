using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Environments;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Chat;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0019 §5.2 and §9: the agent checkpoint is the commit point for an environment capture. The runtime stamps each
/// checkpoint with the boundary it was written at, so a capture is never taken on an intent flush; a checkpoint paired
/// with a capture is written at payload version 3; and a paired checkpoint never resumes without its environment.
/// </summary>
public sealed class ExecutionEnvironmentCheckpointTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task The_intent_flush_and_the_round_checkpoint_are_stamped_with_their_boundary(bool streaming)
    {
        var sink = new RecordingCheckpointSink();
        var client = new ScriptedChatClient();
        client.EnqueueToolCall("clock");

        await RunTurnAsync(client, sink, resume: null, streaming);

        var intent = sink.Saved.Where(checkpoint => checkpoint.Boundary == AgentTurnCheckpointBoundary.ToolIntent).ToList();
        var round = sink.Saved.Where(checkpoint => checkpoint.Boundary == AgentTurnCheckpointBoundary.RoundCompleted).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(sink.Saved.Select(checkpoint => checkpoint.Boundary),
                Has.None.EqualTo(AgentTurnCheckpointBoundary.Unspecified), "every checkpoint the runtime writes is stamped");
            Assert.That(intent, Has.Count.EqualTo(1), "the RFC 0013 intent flush before the tool runs");
            Assert.That(intent[0].CompletedRounds, Is.Zero, "an intent flush is mid-round");
            Assert.That(intent[0].Journal!.Single().State, Is.EqualTo(AgentTurnJournalState.Started));
            Assert.That(round, Has.Count.EqualTo(1));
            Assert.That(round[0].CompletedRounds, Is.EqualTo(1));
            Assert.That(sink.Saved.IndexOf(intent[0]), Is.LessThan(sink.Saved.IndexOf(round[0])));
            Assert.That(sink.Saved.Select(checkpoint => checkpoint.EnvironmentCheckpointId), Has.All.Null,
                "the runtime never pairs a checkpoint with an environment itself");
            Assert.That(sink.Saved.Select(checkpoint => checkpoint.Version), Has.All.LessThanOrEqualTo(2),
                "an unpaired checkpoint keeps the payload version older nodes can read");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task An_approval_suspension_is_stamped_and_the_round_after_approval_is_a_round_boundary(bool streaming)
    {
        var sink = new RecordingCheckpointSink();
        var client = new ScriptedChatClient();
        client.EnqueueToolCall("clock");

        Assert.ThrowsAsync<ToolApprovalRequiredException>(
            async () => await RunTurnAsync(client, sink, resume: null, streaming, ToolApprovalDecision.Pending("needs a human")));

        var suspended = sink.Saved[^1];
        Assert.Multiple(() =>
        {
            Assert.That(suspended.Boundary, Is.EqualTo(AgentTurnCheckpointBoundary.ApprovalSuspended));
            Assert.That(suspended.PendingApproval, Is.Not.Null);
        });

        var resumedSink = new RecordingCheckpointSink();
        await RunTurnAsync(
            client,
            resumedSink,
            new TurnResumeState(suspended, ToolApprovalDecision.Approve("reviewer")),
            streaming);

        var afterApproval = resumedSink.Saved.First();
        Assert.Multiple(() =>
        {
            Assert.That(afterApproval.Boundary, Is.EqualTo(AgentTurnCheckpointBoundary.RoundCompleted),
                "the approved round completes at a round boundary");
            Assert.That(afterApproval.CompletedRounds, Is.EqualTo(suspended.CompletedRounds + 1));
        });
    }

    [Test]
    public void A_checkpoint_written_before_2_3_has_no_boundary_and_no_environment()
    {
        const string v2Payload = """
            {"version":2,"completedRounds":1,"transcript":[{"role":"user","text":"hello"}]}
            """;

        var checkpoint = JsonSerializer.Deserialize<AgentTurnCheckpoint>(
            v2Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Multiple(() =>
        {
            Assert.That(checkpoint!.Boundary, Is.EqualTo(AgentTurnCheckpointBoundary.Unspecified));
            Assert.That(checkpoint.EnvironmentCheckpointId, Is.Null);
        });
    }

    [Test]
    public void The_boundary_and_the_environment_checkpoint_survive_serialization()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var paired = Checkpoint(version: 2) with { Boundary = AgentTurnCheckpointBoundary.ApprovalSuspended };
        paired = paired.WithEnvironmentCheckpoint("snap-7");

        var copy = JsonSerializer.Deserialize<AgentTurnCheckpoint>(JsonSerializer.Serialize(paired, options), options);

        Assert.Multiple(() =>
        {
            Assert.That(copy!.Boundary, Is.EqualTo(AgentTurnCheckpointBoundary.ApprovalSuspended));
            Assert.That(copy.EnvironmentCheckpointId, Is.EqualTo("snap-7"));
            Assert.That(copy.Version, Is.EqualTo(3));
        });
    }

    [TestCase(1)]
    [TestCase(2)]
    public void Pairing_with_an_environment_capture_writes_payload_version_3_and_keeps_everything_else(int version)
    {
        var checkpoint = Checkpoint(version) with
        {
            Boundary = AgentTurnCheckpointBoundary.RoundCompleted,
            ReducedToolCallIds = ["call-1"],
        };

        var paired = checkpoint.WithEnvironmentCheckpoint("snap-1");

        Assert.Multiple(() =>
        {
            Assert.That(paired.Version, Is.EqualTo(3), "a node that cannot restore environments must refuse it");
            Assert.That(paired.EnvironmentCheckpointId, Is.EqualTo("snap-1"));
            Assert.That(paired with { Version = version, EnvironmentCheckpointId = null }, Is.EqualTo(checkpoint));
        });
        Assert.Throws<ArgumentException>(() => checkpoint.WithEnvironmentCheckpoint(" "));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_paired_checkpoint_is_refused_when_no_environment_is_bound_to_the_turn(bool streaming)
    {
        var client = new ScriptedChatClient();
        var paired = Checkpoint(version: 2).WithEnvironmentCheckpoint("snap-1");

        var exception = Assert.ThrowsAsync<InvalidOperationException>(
            async () => await RunTurnAsync(client, new RecordingCheckpointSink(), new TurnResumeState(paired), streaming));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Message, Does.Contain("environment capture"));
            Assert.That(exception.Message, Does.Contain("AddExecutionEnvironments"));
            Assert.That(exception.Message, Does.Not.Contain("snap-1"), "checkpoint IDs are not written into messages");
            Assert.That(client.Requests, Is.Zero, "the model is never asked on a refused resume");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_paired_checkpoint_resumes_when_an_environment_is_bound_to_the_turn(bool streaming)
    {
        var client = new ScriptedChatClient();
        var paired = Checkpoint(version: 2).WithEnvironmentCheckpoint("snap-1");

        using (ExecutionEnvironmentContext.Push(new StubEnvironment()))
            await RunTurnAsync(client, new RecordingCheckpointSink(), new TurnResumeState(paired), streaming);

        Assert.That(client.Requests, Is.EqualTo(1));
        Assert.That(ExecutionEnvironmentContext.Current, Is.Null, "the scope restores the previous binding");
    }

    private static AgentTurnCheckpoint Checkpoint(int version) => new(
        Version: version,
        CompletedRounds: 0,
        Transcript: [new AgentTurnCheckpointMessage("user", "what time is it?")]);

    private static async Task RunTurnAsync(
        IChatClient client,
        ITurnCheckpointSink sink,
        TurnResumeState? resume,
        bool streaming = false,
        ToolApprovalDecision? approval = null)
    {
        var services = new ServiceCollection();
        if (approval is not null)
            services.AddSingleton<IToolApprovalPolicy>(new FixedPolicy(approval));
        using var provider = services.BuildServiceProvider();

        var runtime = new ChatClientRuntime(client, Microsoft.Extensions.Options.Options.Create(new ChatClientRuntimeOptions()));
        var tools = new ToolsFeature().AddFunction(() => "12:00", name: "clock", description: "Returns the time.");
        var definition = new AgentDefinition("environment-agent", [tools]);
        var session = await new DefaultAgentSessionFactory(runtime, provider).CreateSessionAsync("session-1", definition);
        AgentMessage[] input = [AgentMessage.FromText("user", "what time is it?")];

        void Configure(AgentTurnContext context)
        {
            context.Capabilities.Set<ITurnCheckpointSink>(sink);
            if (resume is not null)
                context.Capabilities.Set(resume);
        }

        if (streaming)
        {
            await foreach (var _ in session.InvokeStreamingAsync(input, Configure))
            {
            }

            return;
        }

        await session.InvokeAsync(input, Configure);
    }

    private sealed class RecordingCheckpointSink : ITurnCheckpointSink
    {
        public List<AgentTurnCheckpoint> Saved { get; } = [];

        public ValueTask SaveAsync(AgentTurnCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            Saved.Add(checkpoint);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FixedPolicy(ToolApprovalDecision decision) : IToolApprovalPolicy
    {
        public ValueTask<ToolApprovalDecision> DecideAsync(ToolApprovalRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(decision);
    }

    private sealed class StubEnvironment : IExecutionEnvironment
    {
        public string ProviderId => "fake";

        public EnvironmentIsolation Isolation => EnvironmentIsolation.Container;

        public ValueTask<string> GetHandleAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult("h-1");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
    }

    /// <summary>Issues the queued tool calls, then a final text answer.</summary>
    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly Queue<string> _toolCalls = new();

        public int Requests { get; private set; }

        public void EnqueueToolCall(string toolName) => _toolCalls.Enqueue(toolName);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests++;
            if (_toolCalls.Count > 0)
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    [new FunctionCallContent("call-1", _toolCalls.Dequeue(), new Dictionary<string, object?>())])));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "It is noon.")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var content in response.Messages.SelectMany(message => message.Contents))
            {
                yield return content switch
                {
                    FunctionCallContent call => new ChatResponseUpdate(ChatRole.Assistant, [call]),
                    TextContent text => new ChatResponseUpdate(ChatRole.Assistant, text.Text),
                    _ => new ChatResponseUpdate(ChatRole.Assistant, " "),
                };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
