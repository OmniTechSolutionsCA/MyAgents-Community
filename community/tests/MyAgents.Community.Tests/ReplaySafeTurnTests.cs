using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0013: a tool call that completed before a crash is replayed from the turn journal instead of being invoked
/// again, and a call that was only started is retried with the operation id it recorded, so an external system can
/// deduplicate it.
/// </summary>
public sealed class ReplaySafeTurnTests
{
    [Test]
    public async Task A_completed_call_is_not_invoked_again_when_the_turn_resumes()
    {
        var clock = new CountingTool("clock", "12:00");
        var client = new ScriptedChatClient();
        var sink = new RecordingCheckpointSink();

        // First turn: the model asks for the clock, the tool runs, and the checkpoint that carries the completed
        // journal is saved. The process then "dies" before the model is asked again.
        client.EnqueueToolCall("clock");
        await RunTurnAsync(client, [clock], sink, resume: null);

        Assert.That(clock.Invocations, Is.EqualTo(1), "the tool ran once in the first attempt");
        var checkpoint = sink.Latest;
        Assert.That(checkpoint, Is.Not.Null);
        Assert.That(checkpoint!.Journal, Is.Not.Null.And.Not.Empty, "the checkpoint carries the journal");
        Assert.That(checkpoint.Journal!.Single().State, Is.EqualTo(AgentTurnJournalState.Completed));

        // Second turn: same session, resumed from that checkpoint, and the model asks for the same call id again.
        client.EnqueueToolCall("clock");
        await RunTurnAsync(client, [clock], sink, new TurnResumeState(checkpoint));

        Assert.Multiple(() =>
        {
            Assert.That(clock.Invocations, Is.EqualTo(1), "the completed call was never re-invoked");
            Assert.That(client.ToolResultsSeen, Does.Contain("12:00"),
                "the model still receives the recorded result on the resumed turn");
        });
    }

    [Test]
    public async Task A_started_call_is_retried_with_the_operation_id_it_recorded()
    {
        var clock = new CountingTool("clock", "12:00");
        // A checkpoint written after intent flush but before the call completed: the journal says Started.
        var interrupted = new AgentTurnCheckpoint(
            Version: 2,
            CompletedRounds: 0,
            Transcript: [new AgentTurnCheckpointMessage("user", "what time is it?")],
            Journal:
            [
                new AgentTurnJournalEntry(
                    "call-1", "clock", "{}", "session-1:call-1", AgentTurnJournalState.Started),
            ]);

        var client = new ScriptedChatClient();
        client.EnqueueToolCall("clock", callId: "call-1");
        var sink = new RecordingCheckpointSink();
        await RunTurnAsync(client, [clock], sink, new TurnResumeState(interrupted));

        var completed = sink.Latest!.Journal!.Single();
        Assert.Multiple(() =>
        {
            Assert.That(clock.Invocations, Is.EqualTo(1), "an interrupted call is retried");
            Assert.That(clock.LastOperationId, Is.EqualTo("session-1:call-1"),
                "the retry carries the operation id recorded before the first attempt, not a new one");
            Assert.That(completed.OperationId, Is.EqualTo("session-1:call-1"));
            Assert.That(completed.State, Is.EqualTo(AgentTurnJournalState.Completed));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_turn_interrupted_after_the_intent_flush_retries_the_call_without_asking_the_model_again(
        bool streaming)
    {
        var clock = new CountingTool("clock", "12:00");
        var client = new ScriptedChatClient();
        var sink = new DyingCheckpointSink(dieAfterSaves: 1);

        // First attempt: the intent flush is saved, then the process "dies" at the next checkpoint write. The saved
        // checkpoint is the real one, so its transcript already holds the assistant message that issued the call.
        client.EnqueueToolCall("clock");
        Assert.ThrowsAsync<InvalidOperationException>(
            async () => await RunTurnAsync(client, [clock], sink, resume: null, streaming));

        var interrupted = sink.Latest!;
        Assert.That(interrupted.Journal!.Single().State, Is.EqualTo(AgentTurnJournalState.Started));
        var operationId = interrupted.Journal!.Single().OperationId;
        var requestsBeforeResume = client.Requests;

        // Resume with nothing scripted: a provider issues a new call id every time it is asked, so the recorded
        // operation id only survives if the runtime retries the recorded call itself.
        var resumedSink = new RecordingCheckpointSink();
        await RunTurnAsync(client, [clock], resumedSink, new TurnResumeState(interrupted), streaming);

        Assert.Multiple(() =>
        {
            Assert.That(clock.Invocations, Is.EqualTo(2), "the interrupted call was retried");
            Assert.That(clock.LastOperationId, Is.EqualTo(operationId), "the retry reused the recorded operation id");
            Assert.That(client.Requests - requestsBeforeResume, Is.EqualTo(1),
                "the model was asked once, with the result, not asked to issue the call again");
            Assert.That(client.MalformedRequests, Is.Zero,
                "no request held a tool call without its result, which providers reject");
            Assert.That(resumedSink.Latest!.Journal!.Single().State, Is.EqualTo(AgentTurnJournalState.Completed));
        });
    }

    [Test]
    public void A_checkpoint_written_before_2_1_resumes_with_an_empty_journal()
    {
        const string v1Payload = """
            {"version":1,"completedRounds":1,"transcript":[{"role":"user","text":"hello"}]}
            """;

        var checkpoint = JsonSerializer.Deserialize<AgentTurnCheckpoint>(
            v1Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Multiple(() =>
        {
            Assert.That(checkpoint, Is.Not.Null);
            Assert.That(checkpoint!.Version, Is.EqualTo(1));
            Assert.That(checkpoint.Journal, Is.Null.Or.Empty, "a 2.0.0 checkpoint has no journal and needs no migration");
        });
    }

    // #103: a checkpoint written by newer packages may carry state this build does not know about. Resuming it would
    // drop that state silently (System.Text.Json ignores unknown members), so the turn is refused before it does anything.
    [TestCase(false)]
    [TestCase(true)]
    public void A_checkpoint_with_a_newer_payload_version_is_refused_before_the_model_is_asked(bool streaming)
    {
        var clock = new CountingTool("clock", "12:00");
        var client = new ScriptedChatClient();
        var newer = new AgentTurnCheckpoint(
            Version: 4,
            CompletedRounds: 1,
            Transcript: [new AgentTurnCheckpointMessage("user", "what time is it?")]);

        var exception = Assert.ThrowsAsync<InvalidOperationException>(
            async () => await RunTurnAsync(client, [clock], new RecordingCheckpointSink(), new TurnResumeState(newer), streaming));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Message, Does.Contain("payload version 4"));
            Assert.That(exception.Message, Does.Contain("newer MyAgents packages"));
            Assert.That(client.Requests, Is.Zero, "the model is never asked on a refused resume");
            Assert.That(clock.Invocations, Is.Zero, "no tool runs on a refused resume");
        });
    }

    [TestCase(0)]
    [TestCase(-1)]
    public void A_checkpoint_with_an_invalid_payload_version_is_refused(int version)
    {
        var client = new ScriptedChatClient();
        var invalid = new AgentTurnCheckpoint(
            Version: version,
            CompletedRounds: 0,
            Transcript: [new AgentTurnCheckpointMessage("user", "what time is it?")]);

        var exception = Assert.ThrowsAsync<InvalidOperationException>(
            async () => await RunTurnAsync(client, [], new RecordingCheckpointSink(), new TurnResumeState(invalid)));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Message, Does.Contain($"payload version {version}"));
            Assert.That(client.Requests, Is.Zero);
        });
    }

    [TestCase(1, false)]
    [TestCase(1, true)]
    [TestCase(2, false)]
    [TestCase(2, true)]
    [TestCase(3, false)]
    [TestCase(3, true)]
    public void A_checkpoint_at_every_supported_payload_version_still_resumes(int version, bool streaming)
    {
        var client = new ScriptedChatClient();
        var supported = new AgentTurnCheckpoint(
            Version: version,
            CompletedRounds: 0,
            Transcript: [new AgentTurnCheckpointMessage("user", "what time is it?")]);

        Assert.DoesNotThrowAsync(
            async () => await RunTurnAsync(client, [], new RecordingCheckpointSink(), new TurnResumeState(supported), streaming));
        Assert.That(client.Requests, Is.EqualTo(1), "the resumed turn reaches the model");
    }

    private static async Task<string> RunTurnAsync(
        IChatClient client,
        ITool[] tools,
        ITurnCheckpointSink sink,
        TurnResumeState? resume,
        bool streaming = false)
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var runtime = new ChatClientRuntime(client, Microsoft.Extensions.Options.Options.Create(new ChatClientRuntimeOptions()));
        var features = new IAgentFeature[] { new ToolsFeature(tools) };
        var definition = new AgentDefinition("replay-agent", features);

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
            var text = new List<string>();
            await foreach (var chunk in session.InvokeStreamingAsync(input, Configure))
                text.AddRange(chunk.Output.Select(message => message.Content));
            return string.Join(" ", text);
        }

        var turn = await session.InvokeAsync(input, Configure);
        return string.Join(" ", turn.Output.Select(message => message.Content));
    }

    private sealed class CountingTool(string name, string result) : ITool
    {
        private int _invocations;

        public string Name => name;

        public string? Description => "Returns a fixed value.";

        public int Invocations => Volatile.Read(ref _invocations);

        public string? LastOperationId { get; private set; }

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _invocations);
            LastOperationId = AgentToolContext.Current?.OperationId;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class RecordingCheckpointSink : ITurnCheckpointSink
    {
        public AgentTurnCheckpoint? Latest { get; private set; }

        public ValueTask SaveAsync(AgentTurnCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            Latest = checkpoint;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Saves the first checkpoints, then fails every later write, as a process that died would.</summary>
    private sealed class DyingCheckpointSink(int dieAfterSaves) : ITurnCheckpointSink
    {
        private int _saves;

        public AgentTurnCheckpoint? Latest { get; private set; }

        public ValueTask SaveAsync(AgentTurnCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            if (++_saves > dieAfterSaves)
                throw new InvalidOperationException("The process died before this checkpoint was written.");

            Latest = checkpoint;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Replays one tool call, then a final text answer.</summary>
    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly Queue<string> _toolCalls = new();
        private string _lastCallId = "call-1";

        /// <summary>Tool results the model was given, so a test can assert the journal result was replayed.</summary>
        public List<string> ToolResultsSeen { get; } = [];

        /// <summary>How many times the model was asked.</summary>
        public int Requests { get; private set; }

        /// <summary>Requests holding a tool call with no result, or the same call id twice: a provider rejects both.</summary>
        public int MalformedRequests { get; private set; }

        public void EnqueueToolCall(string toolName, string callId = "call-1")
        {
            _lastCallId = callId;
            _toolCalls.Enqueue(toolName);
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests++;
            var answered = messages
                .SelectMany(message => message.Contents.OfType<FunctionResultContent>())
                .Select(content => content.CallId)
                .ToHashSet(StringComparer.Ordinal);
            var issued = messages
                .SelectMany(message => message.Contents.OfType<FunctionCallContent>())
                .Select(content => content.CallId)
                .ToArray();
            if (issued.Any(callId => !answered.Contains(callId)) || issued.Distinct().Count() != issued.Length)
                MalformedRequests++;

            foreach (var result in messages
                         .SelectMany(message => message.Contents.OfType<FunctionResultContent>())
                         .Select(content => content.Result?.ToString() ?? string.Empty))
            {
                ToolResultsSeen.Add(result);
            }

            if (_toolCalls.Count > 0)
            {
                var name = _toolCalls.Dequeue();
                return Task.FromResult(new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    [new FunctionCallContent(_lastCallId, name, new Dictionary<string, object?>())])));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(
                ChatRole.Assistant, "The recorded time was accepted.")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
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
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
