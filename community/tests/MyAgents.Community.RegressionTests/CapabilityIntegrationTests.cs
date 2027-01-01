using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Memory;
using MyAgents.Runtime.Workers;
using MyAgents.Testing;

namespace MyAgents.Tests;

/// <summary>MyAgents capabilities exercised end to end against the local lfm3:1.7b model.</summary>
[TestFixture]
[Category("Integration")]
[Category("LiveModel")]
[CancelAfter(180_000)]
public sealed class CapabilityIntegrationTests
{
    private const string WeatherTool = "get_weather";

    private IChatClient _chat = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _chat = AgentTestKit.CreateChatClient();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        (_chat as IDisposable)?.Dispose();
    }

    private static ToolsFeature CreateWeatherTool(List<string> calledWith)
    {
        var tools = new ToolsFeature();
        Func<string, string> weather = city =>
        {
            calledWith.Add(city);
            return $"Sunny and 22 C in {city}.";
        };
        tools.AddFunction(weather, WeatherTool, "Gets the current weather for a city.", JsonSerializerOptions.Default);
        return tools;
    }

    private static bool AnyContains(IEnumerable<string> values, string fragment) =>
        values.Any(v => v.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    // ---- Tools ----

    [Test]
    public async Task Tools_RegisteredFunctionIsCalledAndItsResultIsUsed()
    {
        var calledWith = new List<string>();
        var session = AgentTestKit.CreateSession(
            _chat,
            "tools-1",
            [CreateWeatherTool(calledWith)]);

        var result = await session.InvokeAsync(
            AgentTestKit.UserMessage("What is the weather in Paris? Use the get_weather tool."),
            TestContext.CurrentContext.CancellationToken);

        Assert.That(AnyContains(calledWith, "Paris"), Is.True, "get_weather was not called with Paris.");
        Assert.That(AgentTestKit.AssistantText(result), Does.Contain("Sunny").IgnoreCase);
    }

    [Test]
    public async Task Tools_ToolCallObserverRecordsTheCall()
    {
        var observer = new RecordingToolObserver();
        var session = AgentTestKit.CreateSession(
            _chat,
            "tools-2",
            [CreateWeatherTool(new List<string>()), new ToolObserverFeature([observer])]);

        await session.InvokeAsync(
            AgentTestKit.UserMessage("What is the weather in Paris? Use the get_weather tool."),
            TestContext.CurrentContext.CancellationToken);

        Assert.That(observer.CalledTools, Does.Contain(WeatherTool));
    }

    // ---- Tool approvals ----

    [Test]
    public async Task Approvals_DeniedToolIsNotExecuted()
    {
        var calledWith = new List<string>();
        var policy = new RuleBasedToolApprovalPolicy()
            .DenyTool(WeatherTool, "Denied by capability test");
        var session = AgentTestKit.CreateSession(
            _chat,
            "approval-deny-1",
            [CreateWeatherTool(calledWith), new ServiceFeature<IToolApprovalPolicy>(policy)]);

        // A denied call is rejected before the tool runs, and the turn throws that rejection. The throw
        // is the evidence that the model asked for the tool: without a request there is nothing to reject.
        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.InvokeAsync(
                AgentTestKit.UserMessage("What is the weather in Paris? Use the get_weather tool."),
                TestContext.CurrentContext.CancellationToken).AsTask());
        TestContext.Out.WriteLine($"Tool request rejected: {rejected!.Message}");

        Assert.That(rejected!.Message, Does.Contain(WeatherTool).And.Contain("rejected by the approval policy"));
        Assert.That(calledWith, Is.Empty, "A denied tool was still executed.");
    }

    [Test]
    public async Task Approvals_RequiredToolRaisesApprovalAndDoesNotRun()
    {
        var calledWith = new List<string>();
        var policy = new RuleBasedToolApprovalPolicy()
            .RequireApprovalForTool(WeatherTool, "Needs human approval");
        var session = AgentTestKit.CreateSession(
            _chat,
            "approval-require-1",
            [CreateWeatherTool(calledWith), new ServiceFeature<IToolApprovalPolicy>(policy)]);

        var thrown = await Assert.ThrowsAsync<ToolApprovalRequiredException>(() =>
            session.InvokeAsync(
                AgentTestKit.UserMessage("What is the weather in Paris? Use the get_weather tool."),
                TestContext.CurrentContext.CancellationToken).AsTask());

        Assert.That(calledWith, Is.Empty, "The tool ran before approval was granted.");
        Assert.That(thrown!.Approval.Request.ToolName, Is.EqualTo(WeatherTool));
    }

    // ---- Guardrails ----

    [Test]
    public async Task Guardrails_MaxLengthViolationReplacesOverLongReply()
    {
        const string prompt = "Write one long sentence about the ocean.";
        const string replacement = "I'm sorry, but I cannot provide a response to that request.";
        var ct = TestContext.CurrentContext.CancellationToken;

        // Control: the same prompt without the guardrail produces a reply longer than the limit.
        var unguarded = AgentTestKit.CreateSession(_chat, "guardrail-len-control", []);
        var controlReply = AgentTestKit.AssistantText(
            await unguarded.InvokeAsync(AgentTestKit.UserMessage(prompt), ct));
        TestContext.Out.WriteLine($"Unguarded reply: {controlReply}");
        Assert.That(controlReply.Length, Is.GreaterThan(5), "Control reply is not over the limit.");

        // With MaxLength(5), the over-long output is replaced by the guardrail's replacement message.
        var guarded = AgentTestKit.CreateSession(
            _chat,
            "guardrail-len-1",
            [new GuardrailsFeature(new IGuardrailPolicy[] { new MaxLengthGuardrailPolicy(5) })]);
        var guardedReply = AgentTestKit.AssistantText(
            await guarded.InvokeAsync(AgentTestKit.UserMessage(prompt), ct));
        TestContext.Out.WriteLine($"Guarded reply: {guardedReply}");

        Assert.That(guardedReply, Is.EqualTo(replacement));
    }

    [Test]
    public async Task Guardrails_BlocklistedPhraseIsNotReturned()
    {
        const string prompt = "Reply with the single word: pong";
        const string replacement = "I'm sorry, but I cannot provide a response to that request.";
        var ct = TestContext.CurrentContext.CancellationToken;

        // Control: without the guardrail the model says the blocked phrase, so the guarded run
        // is actually exercising the policy.
        var unguarded = AgentTestKit.CreateSession(_chat, "guardrail-block-control", []);
        var controlReply = AgentTestKit.AssistantText(
            await unguarded.InvokeAsync(AgentTestKit.UserMessage(prompt), ct));
        TestContext.Out.WriteLine($"Unguarded reply: {controlReply}");
        Assert.That(controlReply, Does.Contain("pong").IgnoreCase,
            "Control reply does not contain the blocked phrase, so the guardrail was not exercised.");

        // A blocklist hit does not throw: the policy replaces the whole turn with the fallback text.
        var guarded = AgentTestKit.CreateSession(
            _chat,
            "guardrail-block-1",
            [new GuardrailsFeature(new IGuardrailPolicy[] { new BlocklistGuardrailPolicy(["pong"]) })]);
        var guardedReply = AgentTestKit.AssistantText(
            await guarded.InvokeAsync(AgentTestKit.UserMessage(prompt), ct));
        TestContext.Out.WriteLine($"Guarded reply: {guardedReply}");

        Assert.That(guardedReply, Is.EqualTo(replacement));
    }

    // ---- Prompts ----

    [Test]
    public async Task Prompts_SystemPromptChangesReplyStyle()
    {
        var session = AgentTestKit.CreateSession(
            _chat,
            "prompt-1",
            [new SystemPromptFeature("Always reply in capital letters only.")]);

        var result = await session.InvokeAsync(
            AgentTestKit.UserMessage("Say hello."),
            TestContext.CurrentContext.CancellationToken);

        var reply = AgentTestKit.AssistantText(result);
        TestContext.Out.WriteLine($"Reply: {reply}");
        var letters = reply.Where(char.IsLetter).ToList();
        Assert.That(letters, Is.Not.Empty, "Reply has no letters.");

        // The model may slip on a letter or two, so require most letters to be capitals rather than all of them.
        var uppercaseRatio = (double)letters.Count(char.IsUpper) / letters.Count;
        TestContext.Out.WriteLine($"Uppercase ratio: {uppercaseRatio:P0}");
        Assert.That(uppercaseRatio, Is.GreaterThanOrEqualTo(0.8), $"Reply is mostly lowercase: {reply}");
    }

    // ---- Run traces ----

    [Test]
    public async Task RunTraces_WorkerRunIsRecordedInTheSink()
    {
        const string handlerId = "chat";
        const string scopeKey = "capability-tests";
        var ct = TestContext.CurrentContext.CancellationToken;

        var sink = new InMemoryRunTraceSink();
        var backend = new InMemoryAgentRunBackend(TimeProvider.System);
        // TelemetryFeature adds the middleware that writes run trace records to the sink.
        var definition = new AgentDefinition(
            "trace-agent",
            [new ServiceFeature<IRunTraceSink>(sink), new TelemetryFeature()],
            "Trace test agent",
            []);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IAgentRunBackend>(backend);
        services.AddSingleton<IAgentRunHandler>(new ChatAgentRunHandler(
            handlerId,
            AgentTestKit.CreateSessionFactory(_chat, new ServiceCollection().BuildServiceProvider()),
            definition,
            AgentTestKit.JsonInfo<IReadOnlyList<AgentMessage>>(),
            AgentTestKit.JsonInfo<ChatAgentRunCheckpoint>(),
            AgentTestKit.JsonInfo<ToolApprovalDecision>(),
            AgentTestKit.JsonInfo<AgentTurnResult>()));
        services.AddMyAgentsRunWorker(options =>
        {
            options.WorkerId = "capability-test-worker";
            options.ScopeKey = scopeKey;
            options.IdlePollInterval = TimeSpan.FromMilliseconds(50);
        });

        await using var provider = services.BuildServiceProvider();
        var hostedServices = provider.GetServices<IHostedService>().ToList();
        Assert.That(hostedServices, Is.Not.Empty, "No run worker was registered.");

        try
        {
            foreach (var hosted in hostedServices)
            {
                await hosted.StartAsync(ct);
            }

            var messages = AgentTestKit.UserMessage("Reply with the single word: pong");
            var inputJson = JsonSerializer.Serialize(
                (IReadOnlyList<AgentMessage>)messages,
                AgentTestKit.JsonInfo<IReadOnlyList<AgentMessage>>());
            var submission = await backend.SubmitAsync(
                new AgentRunRequest(handlerId, inputJson, "trace-" + Guid.NewGuid(), scopeKey, null, 1, null, null),
                ct);

            AgentRunRecord? record = null;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(120);
            while (DateTimeOffset.UtcNow < deadline)
            {
                record = await backend.GetAsync(submission.RunId, ct);
                if (record is not null && record.Status is AgentRunStatus.Succeeded or AgentRunStatus.Failed
                    or AgentRunStatus.Cancelled or AgentRunStatus.DeadlineExceeded)
                {
                    break;
                }
                await Task.Delay(200, ct);
            }

            Assert.That(record, Is.Not.Null, "Run was never found.");
            Assert.That(record!.Status, Is.EqualTo(AgentRunStatus.Succeeded),
                $"Run did not succeed: {record.FailureCode} {record.FailureMessage}");

            var runIds = await sink.ListRunIdsAsync(ct);
            Assert.That(runIds, Does.Contain(submission.RunId), "The run was not recorded in the trace sink.");

            var records = await sink.ListAsync(submission.RunId, ct);
            Assert.That(records, Is.Not.Empty, "The run has no trace records.");
            TestContext.Out.WriteLine($"Run {submission.RunId} has {records.Count} trace records.");
        }
        finally
        {
            foreach (var hosted in hostedServices)
            {
                await hosted.StopAsync(CancellationToken.None);
            }
        }
    }
}
