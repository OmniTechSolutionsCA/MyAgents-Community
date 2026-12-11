using System.Collections.Concurrent;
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

namespace MyAgents.Community.LoadTests;

/// <summary>
/// RFC 0013 crash windows, end to end: the shipped <see cref="ChatAgentRunHandler"/> and chat runtime write the turn
/// journal to real Postgres under a real lease, the process "dies" at a chosen point (it stops without completing,
/// failing or releasing anything), and the shipped hosted worker recovers the run after the lease expires.
/// The unit tests hand a checkpoint to a resumed turn; this proves the same property through the backend and worker.
/// </summary>
[TestFixture]
[Category("Load")]
public sealed class ReplaySafeCrashRecoveryTests
{
    private const string HandlerId = "replay-safe-crash";
    private const string ToolName = "charge_card";
    private const string ToolResult = "charged:txn-42";

    private static readonly JsonSerializerOptions s_serializerOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private PostgresLoadServer _server = null!;

    /// <summary>Where the first worker dies, in the order the windows occur within one tool round.</summary>
    public enum CrashWindow
    {
        /// <summary>The intent is durable and the tool body has started, but it has not returned.</summary>
        DuringToolCall,

        /// <summary>The tool returned, but the result flush never reached the backend.</summary>
        AfterToolCallBeforeResultFlush,

        /// <summary>The result flush is durable; the process dies before the model sees the result.</summary>
        AfterResultFlush,
    }

    [OneTimeSetUp]
    public async Task StartServerAsync() => _server = await PostgresLoadServer.StartAsync();

    [OneTimeTearDown]
    public async Task StopServerAsync()
    {
        if (_server is not null)
            await _server.DisposeAsync();
    }

    [TestCase(CrashWindow.DuringToolCall, 2)]
    [TestCase(CrashWindow.AfterToolCallBeforeResultFlush, 2)]
    [TestCase(CrashWindow.AfterResultFlush, 1)]
    [CancelAfter(120_000)]
    public async Task A_worker_killed_inside_a_tool_round_is_recovered_without_an_unkeyed_side_effect(
        CrashWindow window,
        int expectedToolInvocations)
    {
        var connectionString = await _server.CreateDatabaseAsync($"replay_{Guid.NewGuid():N}");
        await using var backend = await PostgresLoadServer.CreateBackendAsync(connectionString);
        var metrics = new LoadMetrics();
        var timed = new TimedRunBackend(backend, metrics);

        var tool = new SideEffectTool { CrashOnFirstInvocation = window == CrashWindow.DuringToolCall };
        var client = new StatelessToolThenAnswerClient();
        using var provider = new ServiceCollection().BuildServiceProvider();
        var runtime = new ChatClientRuntime(
            client, Microsoft.Extensions.Options.Options.Create(new ChatClientRuntimeOptions()));
        var definition = new AgentDefinition("replay-safe-agent", [new ToolsFeature([tool])]);
        var handler = new ChatAgentRunHandler(
            HandlerId,
            new DefaultAgentSessionFactory(runtime, provider),
            definition,
            GetTypeInfo<IReadOnlyList<AgentMessage>>(),
            GetTypeInfo<ChatAgentRunCheckpoint>(),
            GetTypeInfo<ToolApprovalDecision>(),
            GetTypeInfo<AgentTurnResult>());

        var inputJson = JsonSerializer.Serialize<IReadOnlyList<AgentMessage>>(
            [AgentMessage.FromText("user", "charge the card")],
            GetTypeInfo<IReadOnlyList<AgentMessage>>());
        var submission = await backend.SubmitAsync(new AgentRunRequest(HandlerId, inputJson, ScopeKey: "replay"));
        var runId = submission.RunId;

        // The worker that dies: it claims for real and its checkpoints go to Postgres under its lease, exactly as the
        // hosted worker wires them. Then it stops mid-round and never completes, fails or releases the run.
        var doomedLease = await backend.ClaimAsync("doomed", TimeSpan.FromSeconds(2));
        Assert.That(doomedLease, Is.Not.Null, "the doomed worker claimed the run");

        var saves = 0;
        var doomedContext = new AgentRunContext(
            doomedLease!,
            async (checkpoint, cancellationToken) =>
            {
                // Save 1 is the intent flush, save 2 is the result flush at the round boundary.
                var save = Interlocked.Increment(ref saves);
                if (window == CrashWindow.AfterToolCallBeforeResultFlush && save == 2)
                    throw new SimulatedProcessDeathException("died before the result flush was written");

                var saved = await backend.SaveCheckpointAsync(doomedLease!, checkpoint, cancellationToken);
                if (window == CrashWindow.AfterResultFlush && save == 2)
                    throw new SimulatedProcessDeathException("died after the result flush was written");

                return saved;
            });

        Assert.ThrowsAsync<SimulatedProcessDeathException>(
            async () => await handler.ExecuteAsync(doomedContext),
            "the doomed worker died inside the tool round");

        var afterCrash = await backend.GetAsync(runId);
        var invocationsBeforeRecovery = tool.Invocations.Count;
        var modelCallsBeforeRecovery = client.Calls;

        // Recovery is the shipped hosted worker, with nothing told to it about the crash.
        await using var farm = await WorkerFarm.StartAsync(
            timed,
            handler,
            new AgentRunWorkerOptions
            {
                MaxConcurrentRuns = 1,
                IdlePollInterval = TimeSpan.FromMilliseconds(20),
                LeaseDuration = TimeSpan.FromSeconds(2),
                LeaseRenewalInterval = TimeSpan.FromSeconds(1),
                BaseRetryDelay = TimeSpan.FromMilliseconds(100),
                MaximumRetryDelay = TimeSpan.FromMilliseconds(100),
                WorkerId = "recovery",
            });

        var record = await WaitForTerminalAsync(backend, runId, TimeSpan.FromSeconds(30));
        await farm.StopAsync();

        var invocations = tool.Invocations.ToArray();
        var operationIds = invocations.Select(invocation => invocation.OperationId).Distinct().ToArray();

        TestContext.Out.WriteLine(
            $"window={window} status={record.Status} attempt={record.Attempt} toolInvocations={invocations.Length} " +
            $"operationIds=[{string.Join(",", operationIds)}] savesByDoomedWorker={saves} " +
            $"modelCalls={client.Calls} failure={record.FailureCode}");

        var artifact = LoadArtifact.Write(
            $"replay-safe-crash-{window}",
            metrics,
            new Dictionary<string, object?>
            {
                ["scenario"] = "replay-safe-crash",
                ["window"] = window.ToString(),
                ["status"] = record.Status.ToString(),
                ["attempt"] = record.Attempt,
                ["toolInvocations"] = invocations.Length,
                ["distinctOperationIds"] = operationIds.Length,
                ["checkpointWritesByDoomedWorker"] = saves,
                ["modelCalls"] = client.Calls,
                ["failureCode"] = record.FailureCode,
            });
        TestContext.Out.WriteLine($"artifact: {artifact}");
        foreach (var shape in client.RequestShapes)
            TestContext.Out.WriteLine($"model request: {shape}");

        Assert.Multiple(() =>
        {
            Assert.That(afterCrash!.CheckpointJson, Does.Contain("journal"),
                "the doomed worker's journal reached Postgres before it died");
            Assert.That(record.Status, Is.EqualTo(AgentRunStatus.Succeeded), "the run recovered on another worker");
            Assert.That(record.Attempt, Is.EqualTo(2), "the crashed attempt consumed an attempt");
            Assert.That(invocations, Has.Length.EqualTo(expectedToolInvocations),
                "the tool ran exactly as often as RFC 0013 allows for this window");
            Assert.That(operationIds, Has.Length.EqualTo(1),
                "every invocation of the call carried the same operation id, so the tool can deduplicate");
            Assert.That(operationIds[0], Is.Not.Null.And.Not.Empty, "the tool was given an operation id");
            Assert.That(invocations.Select(invocation => invocation.RunId).Distinct(), Is.EqualTo(new[] { runId }),
                "the tool context carried the durable run id on both workers");
            Assert.That(client.ToolResultsSeen, Does.Contain(ToolResult),
                "the model was given the tool result after recovery");
            Assert.That(client.MalformedRequests, Is.Empty,
                "every model request paired each tool call with one result, as providers require");
            Assert.That(record.OutputJson, Does.Contain("done"), "the recovering worker's answer is what was stored");
        });

        if (window == CrashWindow.AfterResultFlush)
        {
            Assert.Multiple(() =>
            {
                Assert.That(invocationsBeforeRecovery, Is.EqualTo(1), "the only invocation was the doomed worker's");
                Assert.That(afterCrash!.CheckpointJson, Does.Contain(ToolResult),
                    "the recorded result was durable before the crash");
                Assert.That(client.Calls - modelCallsBeforeRecovery, Is.EqualTo(1),
                    "recovery replayed the recorded result and made only the final model call");
            });
        }
    }

    private static JsonTypeInfo<T> GetTypeInfo<T>()
        => (JsonTypeInfo<T>)s_serializerOptions.GetTypeInfo(typeof(T));

    private static async Task<AgentRunRecord> WaitForTerminalAsync(
        IAgentRunBackend backend,
        string runId,
        TimeSpan timeout)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            var record = await backend.GetAsync(runId);
            Assert.That(record, Is.Not.Null);
            if (record!.Status is AgentRunStatus.Succeeded or AgentRunStatus.Failed
                or AgentRunStatus.Cancelled or AgentRunStatus.DeadlineExceeded)
            {
                return record;
            }

            await Task.Delay(100);
        }

        Assert.Fail($"Run '{runId}' did not reach a terminal state within {timeout}.");
        throw new InvalidOperationException("unreachable");
    }

    /// <summary>Stands in for the process disappearing: nothing catches it, so nothing cleans up after it.</summary>
    private sealed class SimulatedProcessDeathException(string message) : Exception(message);

    /// <summary>A tool with an external side effect: every entry is recorded with the context the runtime gave it.</summary>
    private sealed class SideEffectTool : ITool
    {
        public string Name => ToolName;

        public string? Description => "Charges a card. Not idempotent unless keyed by the operation id.";

        public bool CrashOnFirstInvocation { get; init; }

        public ConcurrentQueue<(string? RunId, string? OperationId)> Invocations { get; } = new();

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
        {
            var current = AgentToolContext.Current;
            Invocations.Enqueue((current?.RunId, current?.OperationId));
            if (CrashOnFirstInvocation && Invocations.Count == 1)
                throw new SimulatedProcessDeathException("died inside the tool call");

            return ValueTask.FromResult(ToolResult);
        }
    }

    /// <summary>
    /// Decides from the conversation alone, as a model does: with no tool result it calls the tool, with one it
    /// answers. Holding no script state is what lets two workers share it across a crash.
    /// </summary>
    private sealed class StatelessToolThenAnswerClient : IChatClient
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ConcurrentQueue<string> ToolResultsSeen { get; } = new();

        /// <summary>One line per model request: each message's role and content kinds, in order.</summary>
        public ConcurrentQueue<string> RequestShapes { get; } = new();

        /// <summary>
        /// Requests a real provider rejects: a tool call with no result after it, or the same call id issued twice.
        /// </summary>
        public ConcurrentQueue<string> MalformedRequests { get; } = new();

        private static string Describe(AIContent content) => content switch
        {
            FunctionCallContent call => $"call({call.CallId})",
            FunctionResultContent result => $"result({result.CallId})",
            _ => "text",
        };

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            var materialized = messages.ToArray();
            RequestShapes.Enqueue(string.Join(" | ", materialized.Select(message =>
                $"{message.Role.Value}:{string.Join(",", message.Contents.Select(Describe))}")));
            var answeredCallIds = materialized
                .SelectMany(message => message.Contents.OfType<FunctionResultContent>())
                .Select(content => content.CallId)
                .ToHashSet(StringComparer.Ordinal);
            var callIds = materialized
                .SelectMany(message => message.Contents.OfType<FunctionCallContent>())
                .Select(content => content.CallId)
                .ToArray();
            if (callIds.Any(callId => !answeredCallIds.Contains(callId)) || callIds.Distinct().Count() != callIds.Length)
                MalformedRequests.Enqueue(RequestShapes.Last());

            var results = materialized
                .SelectMany(message => message.Contents.OfType<FunctionResultContent>())
                .Select(content => content.Result?.ToString() ?? string.Empty)
                .ToArray();
            foreach (var result in results)
                ToolResultsSeen.Enqueue(result);

            return Task.FromResult(results.Length == 0
                ? new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    [new FunctionCallContent("call-1", ToolName, new Dictionary<string, object?>())]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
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
