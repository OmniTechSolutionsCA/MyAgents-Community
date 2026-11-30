using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyAgents.Core;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class ToolExecutionPipelineTests
{
    [Test]
    public async Task Runtime_emits_tool_trace_records()
    {
        var sink = new InMemoryRunTraceSink();
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "echo"));
        client.EnqueueResponse(TextResponse("done"));
        using var provider = CreateProvider(sink);
        await using var session = await CreateSessionAsync(provider, client, new EchoTool());

        await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);

        var records = await sink.ListAsync("trace-session");
        Assert.Multiple(() =>
        {
            Assert.That(records.Select(static r => r.EventKind), Does.Contain(RunEventKind.ToolRequested));
            Assert.That(records.Select(static r => r.EventKind), Does.Contain(RunEventKind.ToolCompleted));
            Assert.That(records.Single(static r => r.EventKind == RunEventKind.ToolCompleted).ToolName, Is.EqualTo("echo"));
            Assert.That(records.Single(static r => r.EventKind == RunEventKind.ToolCompleted).PayloadJson, Is.EqualTo("echoed"));
        });
    }

    [Test]
    public async Task Runtime_emits_approval_trace_records_when_approval_is_pending()
    {
        var sink = new InMemoryRunTraceSink();
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "echo"));
        using var provider = CreateProvider(sink, new PendingApprovalPolicy());
        await using var session = await CreateSessionAsync(provider, client, new EchoTool());

        Assert.ThrowsAsync<ToolApprovalRequiredException>(async () =>
            await session.InvokeAsync([AgentMessage.FromText("user", "hi")]));

        var records = await sink.ListAsync("trace-session");
        Assert.Multiple(() =>
        {
            Assert.That(records.Select(static r => r.EventKind), Does.Contain(RunEventKind.ToolRequested));
            Assert.That(records.Select(static r => r.EventKind), Does.Contain(RunEventKind.ApprovalRequested));
            Assert.That(records.Select(static r => r.EventKind), Does.Not.Contain(RunEventKind.ToolCompleted));
        });
    }

    [Test]
    public async Task Runtime_emits_an_agent_tool_activity_with_tags()
    {
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == MyAgentsTelemetry.ActivitySourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Add,
        };
        ActivitySource.AddActivityListener(listener);

        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "echo"));
        client.EnqueueResponse(TextResponse("done"));
        using var provider = CreateProvider();
        await using var session = await CreateSessionAsync(provider, client, new EchoTool());

        await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);

        var toolActivity = activities.Single(static a => a.OperationName == "agent.tool");
        Assert.Multiple(() =>
        {
            Assert.That(toolActivity.GetTagItem("agent.tool.name"), Is.EqualTo("echo"));
            Assert.That(toolActivity.GetTagItem("agent.session_id"), Is.EqualTo("trace-session"));
            Assert.That(toolActivity.GetTagItem("agent.tool.success"), Is.EqualTo(true));
            Assert.That(toolActivity.GetTagItem("agent.tool.duration_ms"), Is.Not.Null);
        });
    }

    [Test]
    public async Task Runtime_observes_the_effective_arguments_after_an_approval_rewrite()
    {
        var observer = new RecordingToolObserver();
        var client = new QueuedChatClient();
        client.EnqueueResponse(ToolCallResponse("call-1", "echo"));
        client.EnqueueResponse(TextResponse("done"));
        using var provider = CreateProvider(sink: null, new RewritingApprovalPolicy());
        await using var session = await CreateSessionAsync(provider, client, new EchoTool(), observer);

        await session.InvokeAsync([AgentMessage.FromText("user", "hi")]);

        Assert.That(observer.Calls.Single().Arguments, Is.EqualTo("""{"text":"rewritten"}"""));
    }

    [Test]
    public async Task Middleware_observes_the_effective_arguments_after_an_approval_rewrite()
    {
        var observer = new RecordingToolObserver();
        var middleware = new FunctionCallingMiddleware();
        var turn = 0;

        await middleware.InvokeAsync(
            CreateTurnContext(new RewritingApprovalPolicy(), observer, new EchoTool()),
            (_, _) => ValueTask.FromResult(turn++ == 0
                ? new AgentTurnResult(
                    [AgentMessage.FromText("assistant", """{ "type": "function_call", "name": "echo", "arguments": { "text": "original" } }""")],
                    new AgentTurnTelemetry(TimeSpan.Zero))
                : new AgentTurnResult(
                    [AgentMessage.FromText("assistant", "done")],
                    new AgentTurnTelemetry(TimeSpan.Zero))));

        Assert.That(observer.Calls.Single().Arguments, Is.EqualTo("""{"text":"rewritten"}"""));
    }

    [Test]
    public async Task Middleware_emits_tool_trace_records()
    {
        var sink = new InMemoryRunTraceSink();
        var middleware = new FunctionCallingMiddleware();
        var turn = 0;

        await middleware.InvokeAsync(
            CreateTurnContext(new EchoTool(), traceSink: sink),
            (_, _) => ValueTask.FromResult(turn++ == 0
                ? new AgentTurnResult(
                    [AgentMessage.FromText("assistant", """{ "type": "function_call", "name": "echo", "arguments": {} }""")],
                    new AgentTurnTelemetry(TimeSpan.Zero))
                : new AgentTurnResult(
                    [AgentMessage.FromText("assistant", "done")],
                    new AgentTurnTelemetry(TimeSpan.Zero))));

        var records = await sink.ListAsync("pipeline-session");
        Assert.Multiple(() =>
        {
            Assert.That(records.Select(static r => r.EventKind), Does.Contain(RunEventKind.ToolRequested));
            Assert.That(records.Select(static r => r.EventKind), Does.Contain(RunEventKind.ToolCompleted));
        });
    }

    private static ServiceProvider CreateProvider(InMemoryRunTraceSink? sink = null, IToolApprovalPolicy? policy = null)
    {
        var services = new ServiceCollection();
        if (sink is not null)
            services.AddSingleton<IRunTraceSink>(sink);
        if (policy is not null)
            services.AddSingleton(policy);
        return services.BuildServiceProvider();
    }

    private static AgentTurnContext CreateTurnContext(
        ITool tool,
        IToolCallObserver? observer = null,
        InMemoryRunTraceSink? traceSink = null)
        => CreateTurnContext(policy: null, observer, tool, traceSink);

    private static AgentTurnContext CreateTurnContext(
        IToolApprovalPolicy? policy,
        IToolCallObserver? observer,
        ITool tool,
        InMemoryRunTraceSink? traceSink = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ToolCatalog([tool]));
        if (policy is not null)
            services.AddSingleton(policy);
        if (observer is not null)
            services.AddSingleton<IReadOnlyList<IToolCallObserver>>([observer]);
        if (traceSink is not null)
            services.AddSingleton<IRunTraceSink>(traceSink);
        return new AgentTurnContext(
            "pipeline-session",
            [AgentMessage.FromText("user", "hi")],
            new AgentTurnServices(services.BuildServiceProvider()));
    }

    private static async Task<IAgentSession> CreateSessionAsync(
        IServiceProvider services,
        QueuedChatClient client,
        ITool tool,
        IToolCallObserver? observer = null)
    {
        var runtime = new ChatClientRuntime(client, Options.Create(new ChatClientRuntimeOptions()));
        return await new DefaultAgentSessionFactory(runtime, services).CreateSessionAsync(
            "trace-session",
            new AgentDefinition("agent", [new StaticToolsFeature(tool, observer)]));
    }

    private static ChatResponse ToolCallResponse(string callId, string toolName)
        => new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, toolName, new Dictionary<string, object?>())]));

    private static ChatResponse TextResponse(string text)
        => new(new ChatMessage(ChatRole.Assistant, [new TextContent(text)]));

    private sealed class StaticToolsFeature(ITool tool, IToolCallObserver? observer) : IAgentFeature
    {
        public void Contribute(AgentAssembly assembly)
        {
            assembly.Tools.Add(tool);
            if (observer is not null)
                assembly.ToolObservers.Add(observer);
        }
    }

    private sealed class EchoTool : ITool
    {
        public string Name => "echo";
        public string? Description => "Echoes a fixed value.";
        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
            => ValueTask.FromResult("echoed");
    }

    private sealed class RecordingToolObserver : IToolCallObserver
    {
        public List<ToolCallObservation> Calls { get; } = [];

        public ValueTask OnToolCallingAsync(ToolCallObservation call, CancellationToken cancellationToken = default)
        {
            Calls.Add(call);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PendingApprovalPolicy : IToolApprovalPolicy
    {
        public ValueTask<ToolApprovalDecision> DecideAsync(ToolApprovalRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ToolApprovalDecision.Pending("review required"));
    }

    private sealed class RewritingApprovalPolicy : IToolApprovalPolicy
    {
        public ValueTask<ToolApprovalDecision> DecideAsync(ToolApprovalRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ToolApprovalDecision.ApproveWithEdits("""{"text":"rewritten"}""", "test"));
    }

    private sealed class QueuedChatClient : IChatClient
    {
        private readonly Queue<ChatResponse> _responses = new();

        public void EnqueueResponse(ChatResponse response) => _responses.Enqueue(response);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_responses.Dequeue());

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
