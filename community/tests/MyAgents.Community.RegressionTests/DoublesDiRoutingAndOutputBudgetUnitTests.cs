using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Memory;
using MyAgents.Core.Tools;
using MyAgents.Memory;
using MyAgents.Memory.Sqlite;
using MyAgents.Runtime.Chat;
using MyAgents.Runtime.Workers;
using MyAgents.Testing;

namespace MyAgents.Tests;

/// <summary>
/// The MyAgents.Testing doubles, the DI registration extensions, multi-model routing, and ToolOutputBudget.
/// No live model: routing candidates and the agent model are scripted.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class DoublesDiRoutingAndOutputBudgetUnitTests
{
    private static AgentTurnContext Context(string text, string sessionId = "s") =>
        new(sessionId, AgentTestKit.UserMessage(text), new AgentTurnServices(new ServiceCollection().BuildServiceProvider()));

    // ================================================================ InMemoryAgent

    [Test]
    public async Task InMemoryAgent_ReturnsQueuedResultsInOrder_ThenTheFallback()
    {
        var agent = new InMemoryAgent("a")
            .EnqueueResponse("first", promptTokens: 3, completionTokens: 4)
            .EnqueueResponse("second")
            .WithFallbackResponse("fallback");

        var r1 = await agent.InvokeAsync(Context("1"));
        var r2 = await agent.InvokeAsync(Context("2"));
        var r3 = await agent.InvokeAsync(Context("3"));
        var r4 = await agent.InvokeAsync(Context("4"));

        Assert.That(new[] { r1, r2, r3, r4 }.Select(r => r.Output.Single().Content), Is.EqualTo(new[] { "first", "second", "fallback", "fallback" }));
        Assert.That(r1.Output.Single().Role, Is.EqualTo("assistant"));
        Assert.That(r1.Telemetry.PromptTokens, Is.EqualTo(3));
        Assert.That(r1.Telemetry.CompletionTokens, Is.EqualTo(4));
        Assert.That(agent.InvocationCount, Is.EqualTo(4));
        Assert.That(agent.ReceivedContexts[1].Messages.Single().Content, Is.EqualTo("2"));
    }

    [Test]
    public async Task InMemoryAgent_WithNothingQueued_ReturnsAnEmptyAssistantMessage()
    {
        var result = await new InMemoryAgent().InvokeAsync(Context("x"));

        Assert.That(result.Output.Single().Role, Is.EqualTo("assistant"));
        Assert.That(result.Output.Single().Content, Is.Empty);
    }

    [Test]
    public async Task InMemoryAgent_Streaming_YieldsTheNextResultAsOneChunk()
    {
        var agent = new InMemoryAgent().EnqueueResponse("streamed");
        var chunks = new List<AgentTurnResult>();

        await foreach (var chunk in agent.InvokeStreamingAsync(Context("x")))
            chunks.Add(chunk);

        Assert.That(chunks.Single().Output.Single().Content, Is.EqualTo("streamed"));
        Assert.That(agent.InvocationCount, Is.EqualTo(1));
    }

    [Test]
    public async Task InMemoryAgent_Reset_ClearsQueueFallbackAndHistory()
    {
        var agent = new InMemoryAgent().EnqueueResponse("queued").WithFallbackResponse("fb");
        await agent.InvokeAsync(Context("x"));

        agent.Reset();
        var after = await agent.InvokeAsync(Context("y"));

        Assert.That(after.Output.Single().Content, Is.Empty);
        Assert.That(agent.InvocationCount, Is.EqualTo(1));
    }

    [Test]
    public async Task InMemoryAgent_CancelledToken_ThrowsAndRecordsNothing()
    {
        var agent = new InMemoryAgent().EnqueueResponse("never");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThatAsync(async () => await agent.InvokeAsync(Context("x"), cts.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(agent.InvocationCount, Is.Zero);
        Assert.That((await agent.InvokeAsync(Context("x"))).Output.Single().Content, Is.EqualTo("never"), "A cancelled call consumed the queued response.");
    }

    [Test]
    public void InMemoryAgent_NullName_IsRejected() =>
        Assert.Throws<ArgumentNullException>(() => _ = new InMemoryAgent(null!));

    // ================================================================ FakeAgentSession

    private sealed class TaggingMiddleware(string tag, List<string> order) : IAgentMiddleware
    {
        public async ValueTask<AgentTurnResult> InvokeAsync(AgentTurnContext context, Func<AgentTurnContext, CancellationToken, ValueTask<AgentTurnResult>> next, CancellationToken cancellationToken = default)
        {
            order.Add($"{tag}:before");
            var result = await next(context, cancellationToken);
            order.Add($"{tag}:after");
            return result with { Output = [.. result.Output.Select(m => m with { Content = $"{m.Content}+{tag}" })] };
        }
    }

    [Test]
    public async Task FakeSession_RecordsMessages_AndReturnsQueuedResponses()
    {
        await using var session = FakeAgentSession.Create("fake-1").EnqueueResponse("hello").WithFallbackResponse("again");

        var first = await session.InvokeAsync(AgentTestKit.UserMessage("hi"));
        var second = await session.InvokeAsync(AgentTestKit.UserMessage("hi again"));

        Assert.That(session.SessionId, Is.EqualTo("fake-1"));
        Assert.That(first.Output.Single().Content, Is.EqualTo("hello"));
        Assert.That(second.Output.Single().Content, Is.EqualTo("again"));
        Assert.That(session.InvocationCount, Is.EqualTo(2));
        Assert.That(session.ReceivedMessages.Select(m => m.Single().Content), Is.EqualTo(new[] { "hi", "hi again" }));
        Assert.That(session.Capabilities, Is.Empty);
        Assert.That(session.Agent.ReceivedContexts[0].SessionId, Is.EqualTo("fake-1"));
    }

    [Test]
    public async Task FakeSession_RunsMiddlewareInRegistrationOrder()
    {
        var order = new List<string>();
        await using var session = FakeAgentSession
            .CreateWithMiddleware("mw", new TaggingMiddleware("outer", order), new TaggingMiddleware("inner", order))
            .EnqueueResponse("core");

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("x"));

        Assert.That(order, Is.EqualTo(new[] { "outer:before", "inner:before", "inner:after", "outer:after" }));
        Assert.That(result.Output.Single().Content, Is.EqualTo("core+inner+outer"));
    }

    [Test]
    public async Task FakeSession_ConfigureContext_SeesTheContextTheAgentReceives()
    {
        await using var session = FakeAgentSession.Create("cfg");
        AgentTurnContext? configured = null;

        await session.InvokeAsync(AgentTestKit.UserMessage("x"), context => configured = context);

        Assert.That(configured, Is.Not.Null);
        Assert.That(session.Agent.ReceivedContexts.Single(), Is.SameAs(configured));
        Assert.That(configured!.SessionId, Is.EqualTo("cfg"));
    }

    [Test]
    public async Task FakeSession_Streaming_GoesThroughTheAgent()
    {
        await using var session = FakeAgentSession.Create().EnqueueResponse("s1");
        var chunks = new List<AgentTurnResult>();

        await foreach (var chunk in session.InvokeStreamingAsync(AgentTestKit.UserMessage("x")))
            chunks.Add(chunk);

        Assert.That(chunks.Single().Output.Single().Content, Is.EqualTo("s1"));
        Assert.That(session.InvocationCount, Is.EqualTo(1));
    }

    [Test]
    public async Task FakeSession_ServicesAreEmpty()
    {
        await using var session = FakeAgentSession.Create();
        await session.InvokeAsync(AgentTestKit.UserMessage("x"));

        Assert.That(session.Agent.ReceivedContexts.Single().Services.GetService<IChatClient>(), Is.Null);
    }

    // ================================================================ InMemoryAgentRuntime

    [Test]
    public void Runtime_ForAgent_ConfiguresByNameIgnoringCase_AndCreateAgentReturnsIt()
    {
        var runtime = new InMemoryAgentRuntime().ForAgent("Writer", a => a.EnqueueResponse("draft"));

        var created = runtime.CreateAgent(new AgentDefinition("writer", [], "d", []), new AgentAssembly());

        Assert.That(created, Is.SameAs(runtime.GetAgent("WRITER")));
        Assert.That(runtime.CreatedAgents, Is.EqualTo(new[] { created }));
    }

    [Test]
    public void Runtime_CreateAgent_AutoCreatesUnknownAgents_AndListsEachOnce()
    {
        var runtime = new InMemoryAgentRuntime();
        var definition = new AgentDefinition("auto", [], "d", []);

        var first = runtime.CreateAgent(definition, new AgentAssembly());
        var second = runtime.CreateAgent(definition, new AgentAssembly());

        Assert.That(second, Is.SameAs(first));
        Assert.That(runtime.CreatedAgents, Has.Count.EqualTo(1));
        Assert.That(runtime.TryGetAgent("auto"), Is.SameAs(first));
    }

    [Test]
    public void Runtime_GetAgent_Unknown_ThrowsWithGuidance_TryGetReturnsNull()
    {
        var runtime = new InMemoryAgentRuntime();

        var error = Assert.Throws<KeyNotFoundException>(() => runtime.GetAgent("missing"));
        Assert.That(error!.Message, Does.Contain("ForAgent(\"missing\""));
        Assert.That(runtime.TryGetAgent("missing"), Is.Null);
    }

    [Test]
    public async Task Runtime_ResetAll_ClearsAgentsAndTheCreatedList()
    {
        var runtime = new InMemoryAgentRuntime().ForAgent("a", x => x.EnqueueResponse("r"));
        var agent = runtime.CreateAgent(new AgentDefinition("a", [], "d", []), new AgentAssembly());
        await agent.InvokeAsync(Context("x"));

        runtime.ResetAll();

        Assert.That(runtime.CreatedAgents, Is.Empty);
        Assert.That(runtime.GetAgent("a").InvocationCount, Is.Zero);
    }

    [Test]
    public void Runtime_InvalidArguments_AreRejected()
    {
        var runtime = new InMemoryAgentRuntime();
        Assert.Throws(Is.InstanceOf<ArgumentException>(), () => runtime.ForAgent(" ", _ => { }));
        Assert.Throws<ArgumentNullException>(() => runtime.ForAgent("a", null!));
        Assert.Throws<ArgumentNullException>(() => runtime.CreateAgent(null!, new AgentAssembly()));
    }

    [Test]
    public async Task Runtime_DrivesASessionThroughTheSessionFactory()
    {
        var runtime = new InMemoryAgentRuntime().ForAgent("helper", a => a.EnqueueResponse("scripted answer"));
        var factory = new DefaultAgentSessionFactory(runtime, new ServiceCollection().BuildServiceProvider());
        await using var session = factory.CreateSession("rt", new AgentDefinition("helper", [], "d", []));

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("q"));

        Assert.That(AgentTestKit.AssistantText(result), Is.EqualTo("scripted answer"));
        Assert.That(runtime.GetAgent("helper").ReceivedContexts.Single().SessionId, Is.EqualTo("rt"));
    }

    // ================================================================ DI registration

    [Test]
    public void AddMyAgents_RegistersTheDefaults_AndKeepsExistingRegistrations()
    {
        var custom = new AllowAllToolApprovalPolicy();
        var services = new ServiceCollection().AddSingleton<IToolApprovalPolicy>(custom);
        services.AddMyAgents(new InMemoryAgentRuntime());
        services.AddMyAgents();
        using var sp = services.BuildServiceProvider();

        Assert.That(sp.GetRequiredService<IAgentSessionFactory>(), Is.InstanceOf<DefaultAgentSessionFactory>());
        Assert.That(sp.GetRequiredService<IAgentRuntime>(), Is.InstanceOf<InMemoryAgentRuntime>());
        Assert.That(sp.GetRequiredService<IToolApprovalPolicy>(), Is.SameAs(custom));
        Assert.That(sp.GetService<IToolApprovalStore>(), Is.Not.Null);
        Assert.That(sp.GetService<ISessionApprovalMemory>(), Is.Not.Null);
        Assert.That(sp.GetService<IToolApprovalAuditSink>(), Is.Not.Null);
        Assert.That(sp.GetService<IRunTraceSink>(), Is.Not.Null);
        Assert.That(sp.GetService<IProcessRunner>(), Is.Not.Null);
        Assert.That(services.Count(d => d.ServiceType == typeof(IAgentSessionFactory)), Is.EqualTo(1), "Calling AddMyAgents twice duplicated a registration.");
    }

    [Test]
    public void AddMyAgents_RuntimeFactory_IsUsed_AndNullArgumentsAreRejected()
    {
        var runtime = new InMemoryAgentRuntime();
        using var sp = new ServiceCollection().AddMyAgents(_ => runtime).BuildServiceProvider();

        Assert.That(sp.GetRequiredService<IAgentRuntime>(), Is.SameAs(runtime));
        Assert.Throws<ArgumentNullException>(() => ((IServiceCollection)null!).AddMyAgents());
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddMyAgents((IAgentRuntime)null!));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddMyAgents((Func<IServiceProvider, IAgentRuntime>)null!));
    }

    [Test]
    public async Task AddMyAgentsChatRuntime_RunsATurnThroughTheRegisteredChatClient()
    {
        var services = new ServiceCollection()
            .AddSingleton<IChatClient>(new ScriptedChatClient(_ => "from DI"))
            .AddMyAgentsChatRuntime(o => o.DefaultModelId = "m");
        await using var sp = services.BuildServiceProvider();

        Assert.That(sp.GetRequiredService<IOptions<ChatClientRuntimeOptions>>().Value.DefaultModelId, Is.EqualTo("m"));
        await using var session = sp.GetRequiredService<IAgentSessionFactory>().CreateSession("di", new AgentDefinition("di-agent", [], "d", []));
        var result = await session.InvokeAsync(AgentTestKit.UserMessage("q"));

        Assert.That(AgentTestKit.AssistantText(result), Is.EqualTo("from DI"));
    }

    [Test]
    public void AddMyAgentsChatRuntime_WithoutAChatClient_FailsWhenTheRuntimeIsResolved()
    {
        using var sp = new ServiceCollection().AddMyAgentsChatRuntime().BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<IAgentRuntime>());
    }

    [Test]
    public void AddMemoryRetrieval_RequiresAStore_AndWiresRetrieverAndRetention()
    {
        using var without = new ServiceCollection().AddMemoryRetrieval().BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => without.GetRequiredService<IMemoryRetriever>());

        using var sp = new ServiceCollection()
            .AddSingleton<IMemoryStore>(new InMemoryMemoryStore())
            .AddMemoryRetrieval()
            .BuildServiceProvider();
        Assert.That(sp.GetRequiredService<IMemoryRetriever>(), Is.InstanceOf<DefaultMemoryRetriever>());
        Assert.That(sp.GetService<MemoryRetentionService>(), Is.Not.Null);
    }

    [Test]
    public void AddHybridMemoryRetrieval_ServesOneInstanceForBothRetrieverInterfaces()
    {
        using var sp = new ServiceCollection()
            .AddSingleton<IMemoryStore>(new InMemoryMemoryStore())
            .AddHybridMemoryRetrieval()
            .BuildServiceProvider();

        Assert.That(sp.GetRequiredService<IMemoryRetriever>(), Is.SameAs(sp.GetRequiredService<IHybridMemoryRetriever>()));
    }

    [Test]
    public async Task AddDocumentIngestion_BuildsAWorkingIngestor_AndHonoursBuilderChoices()
    {
        var reader = new CompositeDocumentReader();
        var services = new ServiceCollection()
            .AddSingleton<IMemoryStore>(new InMemoryMemoryStore())
            .AddDocumentIngestion(b => b.UseMarkdownChunker().UseDocumentReader(reader).WithChunkingOptions(new TextChunkingOptions(ChunkSize: 500, ChunkOverlap: 0)));
        await using var sp = services.BuildServiceProvider();

        Assert.That(sp.GetRequiredService<IDocumentReader>(), Is.SameAs(reader));
        Assert.That(sp.GetRequiredService<ITextChunker>(), Is.InstanceOf<MarkdownTextChunker>());
        Assert.That(sp.GetService<KnowledgeBaseFeature>(), Is.Not.Null);
        var result = await sp.GetRequiredService<IDocumentIngestor>().IngestAsync("ns", new IngestDocument("kb://a", "# Title\n\nOtters use tools"));
        Assert.That(result.Chunks, Is.Not.Empty);
    }

    [Test]
    public void AddDocumentIngestion_Defaults_AreTheRecursiveChunkerAndCompositeReader()
    {
        using var sp = new ServiceCollection()
            .AddSingleton<IMemoryStore>(new InMemoryMemoryStore())
            .AddDocumentIngestion()
            .BuildServiceProvider();

        Assert.That(sp.GetRequiredService<ITextChunker>(), Is.InstanceOf<RecursiveCharacterTextChunker>());
        Assert.That(sp.GetRequiredService<IDocumentReader>(), Is.InstanceOf<CompositeDocumentReader>());
    }

    [Test]
    public void DocumentIngestionBuilder_Build_WithoutDi_UsesItsChoices()
    {
        var builder = new DocumentIngestionBuilder().WithChunkingOptions(new TextChunkingOptions(ChunkSize: 300, ChunkOverlap: 0));

        Assert.That(builder.Build(new InMemoryMemoryStore()), Is.InstanceOf<DefaultDocumentIngestor>());
        Assert.Throws<ArgumentNullException>(() => builder.Build(null!));
        Assert.Throws<ArgumentNullException>(() => builder.UseChunker(null!));
        Assert.Throws<ArgumentNullException>(() => builder.WithChunkingOptions(null!));
    }

    [Test]
    public async Task AddEpisodicMemory_ResolvesTheStoreAndFeature()
    {
        await using var sp = new ServiceCollection()
            .AddSingleton<IMemoryStore>(new InMemoryMemoryStore())
            .AddEpisodicMemory("episodes")
            .BuildServiceProvider();

        Assert.That(sp.GetService<IEpisodicMemoryStore>(), Is.Not.Null);
        Assert.That(sp.GetService<EpisodicMemoryFeature>(), Is.Not.Null);
        Assert.That(sp.GetService<EpisodicMemoryFeature>(), Is.Not.SameAs(sp.GetService<EpisodicMemoryFeature>()), "The feature should be transient.");
    }

    [Test]
    public async Task AddSqliteMemoryStore_ServesOneStoreForBothStoreInterfaces_AndPersists()
    {
        var path = Path.Combine(Path.GetTempPath(), $"myagents-di-{Guid.NewGuid():N}.db");
        try
        {
            await using (var sp = new ServiceCollection().AddSqliteMemoryStore(path).BuildServiceProvider())
            {
                var store = sp.GetRequiredService<IMemoryStore>();
                Assert.That(store, Is.SameAs(sp.GetRequiredService<IVectorMemoryStore>()));
                Assert.That(sp.GetService<IHybridMemoryRetriever>(), Is.Not.Null);
                await store.SetAsync(new MemoryEntry("k", "ns", "persisted"));
            }

            await using var again = new ServiceCollection().AddSqliteMemoryStore(path).BuildServiceProvider();
            Assert.That((await again.GetRequiredService<IMemoryStore>().GetAsync("ns", "k"))?.Content, Is.EqualTo("persisted"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Test]
    public void AddSqliteMemoryStore_BlankPath_IsRejected() =>
        Assert.Throws(Is.InstanceOf<ArgumentException>(), () => new ServiceCollection().AddSqliteMemoryStore(" "));

    [Test]
    public void AddMyAgentsRunWorker_WiresBatchServicesFromTheBackend_AndAddsTheHostedWorker()
    {
        var backend = new InMemoryAgentRunBackend();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IAgentRunBackend>(backend)
            .AddSingleton<IAgentSessionFactory>(new DefaultAgentSessionFactory(new InMemoryAgentRuntime(), new ServiceCollection().BuildServiceProvider()))
            .AddMyAgentsRunWorker(o => o.WorkerId = "w1");
        using var sp = services.BuildServiceProvider();

        Assert.That(sp.GetRequiredService<IOptions<AgentRunWorkerOptions>>().Value.WorkerId, Is.EqualTo("w1"));
        Assert.That(sp.GetService<AgentRunBatchSubmitter>(), Is.Not.Null);
        Assert.That(sp.GetService<AgentRunBatchReporter>(), Is.Not.Null);
        Assert.That(sp.GetService<AgentRunBatchController>(), Is.Not.Null);
        Assert.That(sp.GetRequiredService<IAgentRunControlPlane>(), Is.SameAs(backend));
        Assert.That(services.Count(d => d.ServiceType == typeof(IHostedService)), Is.EqualTo(1));
    }

    [Test]
    public void AddMyAgentsRunScheduler_AddsTheHostedScheduler_Once()
    {
        var services = new ServiceCollection().AddMyAgentsRunScheduler().AddMyAgentsRunScheduler();

        Assert.That(services.Count(d => d.ServiceType == typeof(IHostedService)), Is.EqualTo(1));
    }

    // ================================================================ multi-model routing

    /// <summary>A routing candidate's model: records calls, reports fixed usage, can fail on demand.</summary>
    private sealed class CandidateModel(string name, long inputTokens = 100, long outputTokens = 50) : IChatClient
    {
        public int Calls { get; private set; }
        public Exception? FailWith { get; set; }
        public bool Disposed { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (FailWith is not null)
                throw FailWith;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"from {name}"))
            {
                Usage = new UsageDetails { InputTokenCount = inputTokens, OutputTokenCount = outputTokens, TotalTokenCount = inputTokens + outputTokens },
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, new string('x', 400));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() => Disposed = true;
    }

    private static readonly ModelPricing Cheap = new("eco", 1m, 2m);
    private static readonly ModelPricing Pricey = new("adv", 10m, 30m);

    private static (MultiModelRoutingChatClient Router, CandidateModel Eco, CandidateModel Std, CandidateModel Adv, InMemoryTokenCostTelemetrySink Sink)
        Router(Action<MultiModelRoutingOptions>? configure = null)
    {
        var eco = new CandidateModel("eco");
        var std = new CandidateModel("std");
        var adv = new CandidateModel("adv");
        var options = new MultiModelRoutingOptions();
        configure?.Invoke(options);
        var sink = new InMemoryTokenCostTelemetrySink();
        var router = new MultiModelRoutingChatClient(
        [
            new ModelCandidate("eco", eco, ModelTier.Economy, Cheap),
            new ModelCandidate("std", std, ModelTier.Standard),
            new ModelCandidate("adv", adv, ModelTier.Advanced, Pricey),
        ], options, sink);
        return (router, eco, std, adv, sink);
    }

    private static ChatMessage[] Ask(string text) => [new ChatMessage(ChatRole.User, text)];

    private static ChatOptions Session(string id) => new() { AdditionalProperties = new AdditionalPropertiesDictionary { ["SessionId"] = id } };

    [TestCase("Please convert this to JSON", "eco")]
    [TestCase("Explain the architecture of the system", "adv")]
    [TestCase("Prove this with a formal proof", "adv")]
    [TestCase("Tell me about otters", "std")]
    public async Task Router_PicksTheTierFromThePrompt(string prompt, string expected)
    {
        var (router, _, _, _, _) = Router();

        var response = await router.GetResponseAsync(Ask(prompt));

        Assert.That(response.Text, Is.EqualTo($"from {expected}"));
    }

    [Test]
    public async Task Router_LongPrompts_GoToTheAdvancedTier_EvenWithEconomyWords()
    {
        var (router, _, _, _, _) = Router();

        var response = await router.GetResponseAsync(Ask("convert " + new string('a', 2600)));

        Assert.That(response.Text, Is.EqualTo("from adv"));
    }

    [Test]
    public async Task Router_PreferredModelAndTier_OverrideTheHeuristics()
    {
        var (router, _, _, _, _) = Router();

        var byModel = await router.GetResponseAsync(Ask("architecture"), new ChatOptions { AdditionalProperties = new() { ["PreferredModel"] = "ECO" } });
        var byTier = await router.GetResponseAsync(Ask("convert json"), new ChatOptions { AdditionalProperties = new() { ["PreferredTier"] = ModelTier.Advanced } });
        var unknown = await router.GetResponseAsync(Ask("tell me"), new ChatOptions { AdditionalProperties = new() { ["PreferredModel"] = "nope" } });

        Assert.That(byModel.Text, Is.EqualTo("from eco"));
        Assert.That(byTier.Text, Is.EqualTo("from adv"));
        Assert.That(unknown.Text, Is.EqualTo("from std"));
    }

    [Test]
    public async Task Router_CustomSelector_WinsUnlessItReturnsNull()
    {
        var (router, _, _, _, _) = Router(o => o.CustomSelector = (msgs, _, candidates) =>
            msgs.Any(m => m.Text.Contains("pick-eco")) ? candidates.Single(c => c.ModelId == "eco") : null);

        Assert.That((await router.GetResponseAsync(Ask("architecture pick-eco"))).Text, Is.EqualTo("from eco"));
        Assert.That((await router.GetResponseAsync(Ask("architecture"))).Text, Is.EqualTo("from adv"));
    }

    [Test]
    public async Task Router_RecordsCostAndTokens_PerCall()
    {
        var (router, _, _, _, sink) = Router();

        await router.GetResponseAsync(Ask("architecture"), Session("s1"));

        var record = sink.GetRecords().Single();
        Assert.That(record.SelectedModelId, Is.EqualTo("adv"));
        Assert.That(record.SelectedTier, Is.EqualTo(ModelTier.Advanced));
        Assert.That(record.SessionId, Is.EqualTo("s1"));
        Assert.That(record.InputTokens, Is.EqualTo(100));
        Assert.That(record.OutputTokens, Is.EqualTo(50));
        Assert.That(record.TotalTokens, Is.EqualTo(150));
        Assert.That(record.EstimatedCostUsd, Is.EqualTo(0.0025m)); // 100 * 10/1M + 50 * 30/1M
        Assert.That(record.FallbackTriggered, Is.False);
        Assert.That(sink.GetTotalCostUsd("S1"), Is.EqualTo(0.0025m));
        Assert.That(sink.GetTotalTokens(), Is.EqualTo(150));
    }

    [Test]
    public void Pricing_CalculatesAndRoundsToSixPlaces()
    {
        Assert.That(new ModelPricing("m", 3m, 15m).CalculateCost(1_000_000, 1_000_000), Is.EqualTo(18m));
        Assert.That(new ModelPricing("m", 1m, 1m).CalculateCost(1, 0), Is.EqualTo(0.000001m));
        Assert.That(new ModelPricing("m", 1m, 1m).CalculateCost(0, 0), Is.Zero);
    }

    [Test]
    public async Task Router_FailedModel_FallsBack_AndRecordsWhy()
    {
        var (router, _, std, adv, sink) = Router();
        std.FailWith = new HttpRequestException("std is down");

        var response = await router.GetResponseAsync(Ask("tell me about otters"));

        Assert.That(response.Text, Is.EqualTo("from adv"), "Fallback should move to the next higher tier.");
        var record = sink.GetRecords().Single();
        Assert.That(record.FallbackTriggered, Is.True);
        Assert.That(record.FallbackReason, Is.EqualTo("std is down"));
        Assert.That(record.SelectedModelId, Is.EqualTo("adv"));
    }

    [Test]
    public async Task Router_ExplicitFallbackCandidate_IsPreferred_AndNeverPickedFirst()
    {
        var primary = new CandidateModel("primary") { FailWith = new InvalidOperationException("boom") };
        var backup = new CandidateModel("backup");
        using var router = new MultiModelRoutingChatClient(
        [
            new ModelCandidate("backup", backup, ModelTier.Standard, IsFallback: true),
            new ModelCandidate("primary", primary, ModelTier.Standard),
        ]);

        var response = await router.GetResponseAsync(Ask("hello"));

        Assert.That(primary.Calls, Is.EqualTo(1));
        Assert.That(response.Text, Is.EqualTo("from backup"));
    }

    [Test]
    public async Task Router_FallbackDisabled_RethrowsTheModelError()
    {
        var (router, _, std, adv, _) = Router(o => o.EnableFallbackCascade = false);
        std.FailWith = new InvalidOperationException("down");

        await Assert.ThatAsync(async () => await router.GetResponseAsync(Ask("hello")), Throws.InvalidOperationException.With.Message.EqualTo("down"));
        Assert.That(adv.Calls, Is.Zero);
    }

    [Test]
    public async Task Router_OnlyCandidateFails_RethrowsTheError()
    {
        var only = new CandidateModel("only") { FailWith = new InvalidOperationException("only down") };
        using var router = new MultiModelRoutingChatClient([new ModelCandidate("only", only)]);

        await Assert.ThatAsync(async () => await router.GetResponseAsync(Ask("x")), Throws.InvalidOperationException.With.Message.EqualTo("only down"));
    }

    [Test]
    public async Task Router_TurnQuotas_RejectAnOverBudgetTurn()
    {
        var (tokens, _, _, _, _) = Router(o => o.MaxTokensPerTurn = 149);
        var (cost, _, _, _, _) = Router(o => o.MaxCostPerTurnUsd = 0.001m);

        await Assert.ThatAsync(async () => await tokens.GetResponseAsync(Ask("hello")), Throws.InstanceOf<TokenBudgetQuotaException>());
        await Assert.ThatAsync(async () => await cost.GetResponseAsync(Ask("architecture")), Throws.InstanceOf<TokenBudgetQuotaException>());
        Assert.That((await cost.GetResponseAsync(Ask("convert json"))).Text, Is.EqualTo("from eco"), "A cheap turn under the cost cap was rejected.");
    }

    [Test]
    public async Task Router_SessionQuota_BlocksTheNextTurn_PerSession()
    {
        var (router, _, std, _, _) = Router(o => o.MaxTokensPerSession = 250);

        await router.GetResponseAsync(Ask("hello"), Session("a"));
        await router.GetResponseAsync(Ask("hello"), Session("a"));
        await Assert.ThatAsync(async () => await router.GetResponseAsync(Ask("hello"), Session("A")), Throws.InstanceOf<TokenBudgetQuotaException>());
        await router.GetResponseAsync(Ask("hello"), Session("b"));
        await router.GetResponseAsync(Ask("hello"));
        await router.GetResponseAsync(Ask("hello"));

        Assert.That(std.Calls, Is.EqualTo(5), "Session ids should compare ignoring case; other sessions and no session are not limited.");
    }

    [Test]
    public async Task Router_SessionCostQuota_UsesTheSnakeCaseKeyToo()
    {
        var (router, _, _, adv, _) = Router(o => o.MaxCostPerSessionUsd = 0.002m);
        var options = new ChatOptions { AdditionalProperties = new() { ["session_id"] = "x" } };

        await router.GetResponseAsync(Ask("architecture"), options);

        await Assert.ThatAsync(async () => await router.GetResponseAsync(Ask("architecture"), options), Throws.InstanceOf<TokenBudgetQuotaException>());
        Assert.That(adv.Calls, Is.EqualTo(1));
    }

    /// <summary>
    /// A turn rejected by a per-turn quota has already been paid for. Its tokens should still count toward the
    /// session total, or a session can keep spending past its limit one rejected turn at a time.
    /// </summary>
    [Test]
    [Ignore("Defect #123: a turn rejected by a per-turn quota is not counted toward the session.")]
    public async Task Router_ATurnRejectedForItsQuota_StillCountsTowardTheSession()
    {
        var (router, _, std, _, _) = Router(o =>
        {
            o.MaxTokensPerTurn = 100;
            o.MaxTokensPerSession = 200;
        });

        for (var i = 0; i < 3; i++)
        {
            try
            {
                await router.GetResponseAsync(Ask("hello"), Session("s"));
            }
            catch (TokenBudgetQuotaException)
            {
                // Each turn uses 150 tokens and is rejected for the 100-token turn cap.
            }
        }

        TestContext.Out.WriteLine($"Model calls made: {std.Calls}");
        Assert.That(std.Calls, Is.LessThanOrEqualTo(2), "The session's 200-token cap did not stop further paid calls.");
    }

    /// <summary>Streaming must enforce the same per-turn quota as the non-streaming path.</summary>
    [Test]
    public async Task Router_Streaming_EnforcesTheTurnQuota()
    {
        var (router, _, _, _, _) = Router(o => o.MaxTokensPerTurn = 10);

        Exception? error = null;
        try
        {
            await foreach (var _ in router.GetStreamingResponseAsync(Ask("hello")))
            {
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }

        Assert.That(error, Is.InstanceOf<TokenBudgetQuotaException>(), "A streamed turn of ~100 estimated tokens passed a 10-token turn cap.");
    }

    [Test]
    public async Task Router_Streaming_RecordsEstimatedUsage_AndBlocksAnExhaustedSession()
    {
        var (router, _, std, _, sink) = Router(o => o.MaxTokensPerSession = 50);

        await foreach (var _ in router.GetStreamingResponseAsync(Ask("hello"), Session("s")))
        {
        }

        var record = sink.GetRecords().Single();
        Assert.That(record.OutputTokens, Is.EqualTo(100), "400 streamed characters should estimate to 100 tokens.");
        await Assert.ThatAsync(async () =>
        {
            await foreach (var _ in router.GetStreamingResponseAsync(Ask("hello"), Session("s")))
            {
            }
        }, Throws.InstanceOf<TokenBudgetQuotaException>());
        Assert.That(std.Calls, Is.EqualTo(1));
    }

    [Test]
    public void Router_ConstructionAndServices()
    {
        Assert.Throws<ArgumentNullException>(() => _ = new MultiModelRoutingChatClient(null!));
        Assert.Throws<ArgumentException>(() => _ = new MultiModelRoutingChatClient([]));

        var (router, eco, std, adv, _) = Router();
        Assert.That(router.GetService(typeof(MultiModelRoutingChatClient)), Is.SameAs(router));
        Assert.That(((IReadOnlyList<ModelCandidate>)router.GetService(typeof(IReadOnlyList<ModelCandidate>))!).Select(c => c.ModelId), Is.EqualTo(new[] { "eco", "std", "adv" }));
        router.Dispose();
        Assert.That(eco.Disposed && std.Disposed && adv.Disposed, Is.True);
    }

    [Test]
    public async Task AddMultiModelRouting_RegistersTheRouterAsTheChatClient_WithASharedSink()
    {
        var eco = new CandidateModel("eco");
        var services = new ServiceCollection().AddMultiModelRouting(b => b
            .AddCandidate("eco", eco, ModelTier.Economy, Cheap)
            .ConfigureOptions(o => o.MaxTokensPerTurn = 1000));
        await using var sp = services.BuildServiceProvider();

        var client = sp.GetRequiredService<IChatClient>();
        Assert.That(client, Is.SameAs(sp.GetRequiredService<MultiModelRoutingChatClient>()));
        await client.GetResponseAsync(Ask("hello"));
        Assert.That(((InMemoryTokenCostTelemetrySink)sp.GetRequiredService<ITokenCostTelemetrySink>()).GetRecords(), Has.Count.EqualTo(1));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddMultiModelRouting(null!));
    }

    [Test]
    public void AddMultiModelRouting_WithNoCandidates_FailsWhenResolved()
    {
        using var sp = new ServiceCollection().AddMultiModelRouting(_ => { }).BuildServiceProvider();

        Assert.Throws<ArgumentException>(() => sp.GetRequiredService<IChatClient>());
    }

    /// <summary>
    /// The router reads the session id from ChatOptions.AdditionalProperties. Behind a MyAgents chat runtime, a
    /// per-session quota should still stop a session that has used its budget.
    /// </summary>
    [Test]
    public async Task AddMultiModelRouting_SessionQuota_AppliesToAnAgentSession()
    {
        var std = new CandidateModel("std");
        var services = new ServiceCollection()
            .AddMultiModelRouting(b => b.AddCandidate("std", std).ConfigureOptions(o => o.MaxTokensPerSession = 100))
            .AddMyAgentsChatRuntime(o => o.DefaultModelId = "std");
        await using var sp = services.BuildServiceProvider();
        await using var session = sp.GetRequiredService<IAgentSessionFactory>().CreateSession("budgeted", new AgentDefinition("routed", [], "d", []));
        var sink = (InMemoryTokenCostTelemetrySink)sp.GetRequiredService<ITokenCostTelemetrySink>();

        await session.InvokeAsync(AgentTestKit.UserMessage("first"));
        Exception? error = null;
        try
        {
            await session.InvokeAsync(AgentTestKit.UserMessage("second"));
        }
        catch (Exception ex)
        {
            error = ex;
        }

        TestContext.Out.WriteLine($"Recorded session ids: {string.Join(",", sink.GetRecords().Select(r => r.SessionId ?? "<null>"))}; calls={std.Calls}");
        Assert.That(ToolPolicyKit.FindInChain<TokenBudgetQuotaException>(error), Is.Not.Null,
            "A session that used 150 of 100 tokens was allowed another model call.");
    }

    // ================================================================ ToolOutputBudget

    private static (IAgentSession Session, ScriptedToolCallClient Model) BudgetSession(ToolOutputBudget budget, int rounds, Func<int, string> output)
    {
        var tool = new ScriptedTool("fetch", (attempt, _, _) => Task.FromResult(output(attempt)));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("fetch", rounds));
        var session = ToolPolicyKit.Session(model, new ChatClientRuntimeOptions { ToolOutputBudget = budget }, [new ToolFeature(tool)]);
        return (session, model);
    }

    private sealed class ToolFeature(ITool tool) : IAgentFeature
    {
        public void Contribute(AgentAssembly assembly) => assembly.Tools.Add(tool);
        public ValueTask ContributeAsync(AgentAssembly assembly, CancellationToken cancellationToken)
        {
            Contribute(assembly);
            return ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task Budget_Off_SendsEveryToolResultUnchanged()
    {
        var tool = new ScriptedTool("fetch", (attempt, _, _) => Task.FromResult(new string('a', 5000)));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("fetch", 2));
        var session = ToolPolicyKit.Session(model, new ChatClientRuntimeOptions(), [new ToolFeature(tool)]);

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("go"));

        Assert.That(ScriptedToolCallClient.ToolResultTexts(model.Requests[^1]).Select(t => t.Length), Is.All.EqualTo(5000));
        Assert.That(result.Telemetry.ToolOutputCharsElided, Is.Zero);
    }

    [Test]
    public async Task Budget_LongResult_IsReplacedByAPreviewMarker()
    {
        var (session, model) = BudgetSession(new ToolOutputBudget { MaxResultCharacters = 100, KeepRecentResults = 5 }, 1, _ => new string('z', 1000));

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("go"));

        var sent = ScriptedToolCallClient.ToolResultTexts(model.Requests[^1]).Single();
        TestContext.Out.WriteLine(sent);
        using var marker = JsonDocument.Parse(sent);
        Assert.That(marker.RootElement.GetProperty("elided").GetBoolean(), Is.True);
        Assert.That(marker.RootElement.GetProperty("tool").GetString(), Is.EqualTo("fetch"));
        Assert.That(marker.RootElement.GetProperty("originalChars").GetInt32(), Is.EqualTo(1000));
        Assert.That(marker.RootElement.GetProperty("keptChars").GetInt32(), Is.EqualTo(100));
        Assert.That(marker.RootElement.GetProperty("preview").GetString(), Is.EqualTo(new string('z', 100)));
        Assert.That(result.Telemetry.ToolOutputCharsElided, Is.EqualTo(900));
    }

    [Test]
    public async Task Budget_ShortResultsOutsideTheKeepWindow_AreMarkedButKeepTheirText()
    {
        var (session, model) = BudgetSession(new ToolOutputBudget { MaxResultCharacters = 1000, KeepRecentResults = 1 }, 3, attempt => $"result {attempt}");

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("go"));

        var sent = ScriptedToolCallClient.ToolResultTexts(model.Requests[^1]);
        TestContext.Out.WriteLine(string.Join("\n", sent));
        Assert.That(sent[^1], Is.EqualTo("result 3"), "The newest result should be sent as is.");
        Assert.That(sent[0], Does.Contain("\"elided\":true").And.Contain("result 1"));
        Assert.That(sent[1], Does.Contain("\"elided\":true").And.Contain("result 2"));
        Assert.That(result.Telemetry.ToolOutputCharsElided, Is.Zero, "Nothing was cut, so nothing was elided.");
    }

    [Test]
    public async Task Budget_KeepRecentZero_MarksEveryResult()
    {
        var (session, model) = BudgetSession(new ToolOutputBudget { MaxResultCharacters = 1000, KeepRecentResults = 0 }, 2, a => $"r{a}");

        await session.InvokeAsync(AgentTestKit.UserMessage("go"));

        Assert.That(ScriptedToolCallClient.ToolResultTexts(model.Requests[^1]), Is.All.Contain("\"elided\":true"));
    }

    [Test]
    public async Task Budget_AResultIsReducedOnlyOnce()
    {
        var reducer = new CountingReducer();
        var (session, _) = BudgetSession(new ToolOutputBudget { MaxResultCharacters = 10, KeepRecentResults = 0, Reducer = reducer }, 3, a => new string('q', 50));

        await session.InvokeAsync(AgentTestKit.UserMessage("go"));

        Assert.That(reducer.CallIds, Is.Unique, "A result was reduced more than once.");
        Assert.That(reducer.CallIds, Has.Count.EqualTo(3));
    }

    private sealed class CountingReducer : IToolOutputReducer
    {
        public List<string> CallIds { get; } = [];
        public List<ToolOutputReduction> Reductions { get; } = [];

        public ValueTask<string> ReduceAsync(ToolOutputReduction reduction, CancellationToken cancellationToken = default)
        {
            CallIds.Add(reduction.CallId);
            Reductions.Add(reduction);
            return ValueTask.FromResult($"[reduced {reduction.ToolName} {reduction.OriginalLength}]");
        }
    }

    [Test]
    public async Task Budget_CustomReducer_ReceivesTheDetails_AndItsTextIsSent()
    {
        var reducer = new CountingReducer();
        var (session, model) = BudgetSession(new ToolOutputBudget { MaxResultCharacters = 20, KeepRecentResults = 5, Reducer = reducer }, 1, _ => new string('w', 60));

        await session.InvokeAsync(AgentTestKit.UserMessage("go"));

        var reduction = reducer.Reductions.Single();
        Assert.That(reduction.ToolName, Is.EqualTo("fetch"));
        Assert.That(reduction.Preview, Is.EqualTo(new string('w', 20)));
        Assert.That(reduction.OriginalLength, Is.EqualTo(60));
        Assert.That(reduction.MaxCharacters, Is.EqualTo(20));
        Assert.That(ScriptedToolCallClient.ToolResultTexts(model.Requests[^1]).Single(), Is.EqualTo("[reduced fetch 60]"));
    }

    [Test]
    public async Task Budget_ResultExactlyAtTheLimit_IsNotCut()
    {
        var (session, model) = BudgetSession(new ToolOutputBudget { MaxResultCharacters = 50, KeepRecentResults = 5 }, 1, _ => new string('e', 50));

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("go"));

        Assert.That(ScriptedToolCallClient.ToolResultTexts(model.Requests[^1]).Single(), Is.EqualTo(new string('e', 50)));
        Assert.That(result.Telemetry.ToolOutputCharsElided, Is.Zero);
    }

    [TestCase(0, 1)]
    [TestCase(-5, 1)]
    [TestCase(100, -1)]
    public void Budget_InvalidSettings_AreRejectedByTheRuntime(int maxChars, int keepRecent)
    {
        var options = new ChatClientRuntimeOptions
        {
            DefaultModelId = "m",
            ToolOutputBudget = new ToolOutputBudget { MaxResultCharacters = maxChars, KeepRecentResults = keepRecent },
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new ChatClientRuntime(new ScriptedChatClient(_ => "x"), Options.Create(options)));
    }

    [Test]
    public void Budget_Defaults_AreTwoRecentAndFourThousandCharacters()
    {
        var budget = new ToolOutputBudget();

        Assert.That(budget.KeepRecentResults, Is.EqualTo(2));
        Assert.That(budget.MaxResultCharacters, Is.EqualTo(4000));
        Assert.That(budget.Reducer, Is.Null);
    }
}
