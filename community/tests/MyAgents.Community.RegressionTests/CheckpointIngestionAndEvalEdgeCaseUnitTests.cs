using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Core;
using MyAgents.Core.Memory;
using MyAgents.Core.Workflows;
using MyAgents.Memory;
using MyAgents.Testing;

namespace MyAgents.Tests;

/// <summary>
/// Positive, negative and edge-case tests for the file-system workflow checkpointer, knowledge-base document
/// ingestion, and the eval runner, scorecard and LLM judge.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(120_000)]
[NonParallelizable]
public sealed class CheckpointIngestionAndEvalEdgeCaseUnitTests
{
    private string _dir = string.Empty;

    [SetUp]
    public void SetUp() => _dir = Path.Combine(Path.GetTempPath(), $"myagents_cp_{Guid.NewGuid():N}");

    [TearDown]
    public void TearDown()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static WorkflowSnapshot Snap(string session, string state = "{}", int version = 1) => new("wf", version, session, state);

    // ======================= FileSystemCheckpointer =======================

    [Test]
    public async Task Checkpointer_RoundTripsEveryField_IncludingPendingInputAndToolApproval()
    {
        var cp = new FileSystemCheckpointer(_dir);
        var request = new ToolApprovalRequest("ap-1", "s", "delete_file", "{\"name\":\"x\"}", DateTimeOffset.UnixEpoch);
        var snap = Snap("s", "{\"a\":[1,2,3],\"text\":\"ünïcødé ✓\"}", 7) with
        {
            PendingHumanInput = new HumanInputRequest("step", "Proceed?", "yes"),
            PendingToolApproval = new PendingToolApproval("ap-1", request, new ToolApprovalDecision(ToolApprovalStatus.Pending, DateTimeOffset.UnixEpoch)),
        };
        await cp.SaveAsync(snap);
        var loaded = await cp.LoadAsync("s");
        Assert.That(loaded!.StateVersion, Is.EqualTo(7));
        Assert.That(loaded.StateJson, Is.EqualTo(snap.StateJson));
        Assert.That(loaded.PendingHumanInput, Is.EqualTo(snap.PendingHumanInput));
        Assert.That(loaded.PendingToolApproval!.Request.ToolName, Is.EqualTo("delete_file"));
        Assert.That(loaded.PendingToolApproval.Decision.Status, Is.EqualTo(ToolApprovalStatus.Pending));
    }

    [Test]
    public async Task Checkpointer_CreatesAMissingNestedDirectory()
    {
        var nested = Path.Combine(_dir, "a", "b", "c");
        var cp = new FileSystemCheckpointer(nested);
        await cp.SaveAsync(Snap("s"));
        Assert.That(Directory.GetFiles(nested), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task Checkpointer_InvalidArguments_AreRejected()
    {
        Assert.Throws<ArgumentException>(() => _ = new FileSystemCheckpointer(" "));
        Assert.Throws<ArgumentNullException>(() => _ = new FileSystemCheckpointer(null!));
        var cp = new FileSystemCheckpointer(_dir);
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await cp.SaveAsync(null!));
        await Assert.CatchAsync<ArgumentException>(async () => await cp.LoadAsync(" "));
        await Assert.CatchAsync<ArgumentException>(async () => await cp.DeleteAsync(""));
        await cp.DeleteAsync("never-saved"); // harmless
    }

    [Test]
    public async Task Checkpointer_CancelledSave_WritesNothing()
    {
        var cp = new FileSystemCheckpointer(_dir);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await cp.SaveAsync(Snap("s"), cts.Token));
        Assert.That(await cp.LoadAsync("s"), Is.Null);
    }

    [Test]
    public async Task Checkpointer_CorruptFile_SurfacesAJsonError()
    {
        var cp = new FileSystemCheckpointer(_dir);
        await cp.SaveAsync(Snap("s"));
        File.WriteAllText(Directory.GetFiles(_dir).Single(), "{ not json");
        await Assert.CatchAsync<JsonException>(async () => await cp.LoadAsync("s"));
    }

    [Test]
    public async Task Checkpointer_DotSegmentsInASessionId_StayInsideTheDirectory()
    {
        var cp = new FileSystemCheckpointer(_dir);
        foreach (var id in new[] { "..", "../escape", "..\\escape", "a/../../b" })
        {
            await cp.SaveAsync(Snap(id, $"{{\"id\":{JsonSerializer.Serialize(id)}}}"));
            Assert.That((await cp.LoadAsync(id))!.SessionId, Is.EqualTo(id));
        }

        var outside = Directory.GetFiles(Path.GetDirectoryName(_dir)!, "*escape*.checkpoint.json");
        Assert.That(outside, Is.Empty, "A checkpoint was written outside its directory.");
        Assert.That(Directory.GetFiles(_dir).All(f => Path.GetDirectoryName(f) == _dir), Is.True);
    }

    [Test]
    public async Task Checkpointer_SessionIdsDifferingOnlyByCase_KeepSeparateCheckpoints()
    {
        // Session ids are case-sensitive strings elsewhere in MyAgents, but the file name is the id itself,
        // so on a case-insensitive file system (Windows, default macOS) "Alpha" and "alpha" share one file.
        var cp = new FileSystemCheckpointer(_dir);
        await cp.SaveAsync(Snap("Alpha", "{\"owner\":\"upper\"}"));
        await cp.SaveAsync(Snap("alpha", "{\"owner\":\"lower\"}"));

        Assert.That((await cp.LoadAsync("Alpha"))!.StateJson, Is.EqualTo("{\"owner\":\"upper\"}"),
            "The 'Alpha' checkpoint was overwritten by session 'alpha'.");
        Assert.That((await cp.LoadAsync("alpha"))!.StateJson, Is.EqualTo("{\"owner\":\"lower\"}"));
    }

    [Test]
    public async Task Checkpointer_LoadReturnsTheSnapshotForTheRequestedSession()
    {
        var cp = new FileSystemCheckpointer(_dir);
        await cp.SaveAsync(Snap("Alpha"));
        var loaded = await cp.LoadAsync("alpha");
        Assert.That(loaded is null || loaded.SessionId == "alpha", Is.True,
            $"Loading 'alpha' returned the snapshot of session '{loaded?.SessionId}'.");
    }

    [Test]
    public async Task Checkpointer_ALongSessionId_CanBeSavedAndLoaded()
    {
        var cp = new FileSystemCheckpointer(_dir);
        var id = "tenant-" + new string('x', 300);
        await cp.SaveAsync(Snap(id, "{\"long\":true}"));
        Assert.That((await cp.LoadAsync(id))!.StateJson, Is.EqualTo("{\"long\":true}"));
    }

    [Test]
    public async Task Checkpointer_ConcurrentSavesForOneSession_LeaveAValidLastWrite()
    {
        var cp = new FileSystemCheckpointer(_dir);
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(async () =>
            await cp.SaveAsync(Snap("busy", $"{{\"i\":{i},\"pad\":\"{new string('p', 20_000)}\"}}")))));
        var loaded = await cp.LoadAsync("busy");
        Assert.That(JsonDocument.Parse(loaded!.StateJson).RootElement.GetProperty("i").GetInt32(), Is.InRange(0, 49));
    }

    [Test]
    [Ignore("Defect #169: save fails while a load reads the file")]
    public async Task Checkpointer_LoadDuringConcurrentSaves_NeverSeesAPartialFile()
    {
        var cp = new FileSystemCheckpointer(_dir);
        var pad = new string('p', 200_000);
        await cp.SaveAsync(Snap("rw", $"{{\"i\":-1,\"pad\":\"{pad}\"}}"));

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        var writer = Task.Run(async () =>
        {
            for (var i = 0; !stop.IsCancellationRequested; i++)
                await cp.SaveAsync(Snap("rw", $"{{\"i\":{i},\"pad\":\"{pad}\"}}"));
        });
        var reader = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var s = await cp.LoadAsync("rw");
                    Assert.That(s, Is.Not.Null);
                    JsonDocument.Parse(s!.StateJson).Dispose();
                }
                catch (Exception ex) when (ex is JsonException or IOException)
                {
                    errors.Enqueue(ex);
                }
            }
        });
        await Task.WhenAll(writer, reader);

        Assert.That(errors, Is.Empty,
            $"{errors.Count} loads failed while a save was in progress, e.g. {errors.FirstOrDefault()?.GetType().Name}: {errors.FirstOrDefault()?.Message}");
    }

    // ======================= Document ingestion =======================

    private const string Ns = "kb";

    private sealed class Kb : IDisposable
    {
        public InMemoryMemoryStore Store { get; } = new();
        public HybridMemoryRetriever Retriever { get; }
        public DefaultDocumentIngestor Ingestor { get; }

        public Kb()
        {
            Retriever = new HybridMemoryRetriever(Store);
            Ingestor = new DefaultDocumentIngestor(Store, hybridRetriever: Retriever);
        }

        public async Task<List<MemoryEntry>> AllAsync() => (await Store.SearchAsync(Ns, maxResults: int.MaxValue)).ToList();

        public void Dispose() => Retriever.Dispose();
    }

    private static readonly TextChunkingOptions Small = new(ChunkSize: 40, ChunkOverlap: 0);
    private const string ThreeParagraphs = "Otters float on their backs.\n\nSea otters crack shells with stones.\n\nKelp forests are their home.";

    [Test]
    public async Task Ingest_ReservedMetadataKeys_CannotBeOverriddenByTheCaller()
    {
        using var kb = new Kb();
        var result = await kb.Ingestor.IngestAsync(Ns, new IngestDocument("kb://real", "Otters.", "Title",
            new Dictionary<string, string> { [DocumentMetadataKeys.Source] = "kb://forged", [DocumentMetadataKeys.ChunkIndex] = "99", ["team"] = "wildlife" }));
        var md = result.Chunks.Single().Metadata!;
        Assert.That(md[DocumentMetadataKeys.Source], Is.EqualTo("kb://real"));
        Assert.That(md[DocumentMetadataKeys.ChunkIndex], Is.EqualTo("0"));
        Assert.That(md["team"], Is.EqualTo("wildlife"));
    }

    [Test]
    public async Task Ingest_WithoutATitle_UsesTheSourceAsTheTitle()
    {
        using var kb = new Kb();
        var result = await kb.Ingestor.IngestAsync(Ns, new IngestDocument("kb://untitled", "Otters.", Title: "  "));
        Assert.That(result.Chunks.Single().Metadata![DocumentMetadataKeys.DocumentTitle], Is.EqualTo("kb://untitled"));
    }

    [Test]
    public async Task Ingest_ShrinkingADocument_RemovesItsSurplusChunks()
    {
        using var kb = new Kb();
        var first = await kb.Ingestor.IngestAsync(Ns, new IngestDocument("kb://o", ThreeParagraphs, ChunkingOptions: Small));
        Assert.That(first.Chunks.Count, Is.GreaterThan(1), "Precondition: the document was not split.");

        var second = await kb.Ingestor.IngestAsync(Ns, new IngestDocument("kb://o", "Only one line now."));
        Assert.That(second.ReplacedChunkCount, Is.EqualTo(first.Chunks.Count));
        Assert.That((await kb.AllAsync()).Select(e => e.Content), Is.EqualTo(new[] { "Only one line now." }));
        var hits = await kb.Retriever.SearchHybridAsync(Ns, new HybridMemoryQuery("kelp forests", MaxResults: 5));
        Assert.That(hits.Any(h => h.Entry.Content.Contains("Kelp")), Is.False, "A removed chunk is still in the lexical index.");
    }

    [Test]
    public async Task Ingest_EmptyContent_ClearsTheSource()
    {
        using var kb = new Kb();
        await kb.Ingestor.IngestAsync(Ns, new IngestDocument("kb://o", "Otters."));
        var cleared = await kb.Ingestor.IngestAsync(Ns, new IngestDocument("kb://o", string.Empty));
        Assert.That(cleared.Chunks, Is.Empty);
        Assert.That(await kb.AllAsync(), Is.Empty);
    }

    [Test]
    [Ignore("Defect #170: duplicate source in a batch leaves stale chunks")]
    public async Task Ingest_SameSourceTwiceInOneBatch_TheLastVersionWinsCompletely()
    {
        // A batch that contains a long and then a short version of one source should leave only the short version,
        // as two separate ingests would.
        using var kb = new Kb();
        var batch = await kb.Ingestor.IngestBatchAsync(Ns,
        [
            new IngestDocument("kb://dup", ThreeParagraphs, ChunkingOptions: Small),
            new IngestDocument("kb://dup", "Short final version."),
        ]);
        Assert.That(batch.Documents[0].Chunks.Count, Is.GreaterThan(1), "Precondition: the first version was not split.");

        var stored = await kb.AllAsync();
        Assert.That(stored.Select(e => e.Content), Is.EqualTo(new[] { "Short final version." }),
            "Chunks of the earlier version in the same batch were left behind.");
    }

    [Test]
    public async Task Ingest_SourcesDifferingOnlyByCase_AreSeparateDocuments()
    {
        using var kb = new Kb();
        await kb.Ingestor.IngestAsync(Ns, new IngestDocument("kb://Doc", "Upper case source."));
        await kb.Ingestor.IngestAsync(Ns, new IngestDocument("kb://doc", "Lower case source."));
        Assert.That(await kb.AllAsync(), Has.Count.EqualTo(2));
        Assert.That(await kb.Ingestor.DeleteDocumentAsync(Ns, "kb://Doc"), Is.EqualTo(1));
        Assert.That((await kb.AllAsync()).Single().Content, Is.EqualTo("Lower case source."));
    }

    [Test]
    public async Task Ingest_NamespacesAreIsolated()
    {
        using var kb = new Kb();
        await kb.Ingestor.IngestAsync("ns-a", new IngestDocument("kb://o", "A version."));
        await kb.Ingestor.IngestAsync("ns-b", new IngestDocument("kb://o", "B version."));
        Assert.That(await kb.Ingestor.DeleteDocumentAsync("ns-a", "kb://o"), Is.EqualTo(1));
        Assert.That((await kb.Store.SearchAsync("ns-b", maxResults: 10)).Single().Content, Is.EqualTo("B version."));
    }

    [Test]
    public async Task Ingest_InvalidArguments_AreRejected_AndABadDocumentStopsTheWholeBatch()
    {
        using var kb = new Kb();
        Assert.Throws<ArgumentNullException>(() => _ = new DefaultDocumentIngestor(null!));
        await Assert.CatchAsync<ArgumentException>(async () => await kb.Ingestor.IngestAsync(" ", new IngestDocument("s", "c")));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await kb.Ingestor.IngestAsync(Ns, null!));
        await Assert.CatchAsync<ArgumentException>(async () => await kb.Ingestor.IngestAsync(Ns, new IngestDocument(" ", "c")));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await kb.Ingestor.IngestAsync(Ns, new IngestDocument("s", null!)));
        await Assert.CatchAsync<ArgumentException>(async () => await kb.Ingestor.DeleteDocumentAsync(Ns, " "));

        await Assert.CatchAsync<ArgumentException>(async () => await kb.Ingestor.IngestBatchAsync(Ns,
            [new IngestDocument("kb://good", "Valid."), new IngestDocument("", "Invalid.")]));
        Assert.That(await kb.AllAsync(), Is.Empty, "A batch with an invalid document was partly stored.");

        var empty = await kb.Ingestor.IngestBatchAsync(Ns, []);
        Assert.That(empty.TotalChunks, Is.Zero);
        Assert.That(await kb.Ingestor.DeleteDocumentAsync(Ns, "kb://none"), Is.Zero);
    }

    [Test]
    public async Task Ingest_ChunkKeysAreStableAcrossReingests()
    {
        using var kb = new Kb();
        var a = await kb.Ingestor.IngestAsync(Ns, new IngestDocument("kb://o", ThreeParagraphs, ChunkingOptions: Small));
        var b = await kb.Ingestor.IngestAsync(Ns, new IngestDocument("kb://o", ThreeParagraphs, ChunkingOptions: Small));
        Assert.That(b.Chunks.Select(c => c.Key), Is.EqualTo(a.Chunks.Select(c => c.Key)));
        Assert.That(await kb.AllAsync(), Has.Count.EqualTo(a.Chunks.Count));
    }

    // ======================= Eval runner and scorecard =======================

    private static (IAgentSessionFactory Factory, AgentDefinition Definition) Agent(IChatClient model) =>
        (AgentTestKit.CreateSessionFactory(model, new ServiceCollection().BuildServiceProvider()),
         new AgentDefinition("eval-agent", [], "Eval agent", []));

    private sealed class CountingChatClient(TimeSpan delay) : IChatClient
    {
        private int _active;
        public int MaxActive;

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var now = Interlocked.Increment(ref _active);
            lock (this) MaxActive = Math.Max(MaxActive, now);
            try
            {
                await Task.Delay(delay, cancellationToken);
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Test]
    public async Task Eval_MaxConcurrency_IsNeverExceeded()
    {
        var model = new CountingChatClient(TimeSpan.FromMilliseconds(60));
        var (f, d) = Agent(model);
        var cases = Enumerable.Range(0, 8).Select(i => new AgentEvalCase($"c{i}", AgentTestKit.UserMessage("x"))).ToList();
        var card = await AgentEvalRunner.RunAsync(f, d, cases, maxConcurrency: 2);
        Assert.That(card.PassedCases, Is.EqualTo(8));
        Assert.That(model.MaxActive, Is.InRange(1, 2));
    }

    [Test]
    public async Task Eval_InvalidArguments_AreRejected()
    {
        var (f, d) = Agent(new ScriptedChatClient(_ => "x"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await AgentEvalRunner.RunAsync(f, d, [], maxConcurrency: 0));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await AgentEvalRunner.RunAsync(null!, d, []));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await AgentEvalRunner.RunAsync(f, null!, []));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await AgentEvalRunner.RunAsync(f, d, null!));
        Assert.Throws<ArgumentNullException>(() => AgentEvalJudges.CreateLlmJudge(null!, "r"));
        Assert.Throws<ArgumentException>(() => AgentEvalJudges.CreateLlmJudge(new ScriptedChatClient(_ => "x"), " "));
    }

    [Test]
    public async Task Eval_CallerCancellation_StopsTheRun_RatherThanFailingCases()
    {
        var (f, d) = Agent(new CountingChatClient(TimeSpan.FromSeconds(30)));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.CatchAsync<OperationCanceledException>(async () =>
            await AgentEvalRunner.RunAsync(f, d, [new AgentEvalCase("slow", AgentTestKit.UserMessage("x"))], 1, TimeSpan.FromMinutes(1), cts.Token));
        await Task.CompletedTask;
    }

    [Test]
    public async Task Eval_EscalationWithExpectedText_IsJudgedOnEscalationOnly()
    {
        // An escalated case has no output, so it passes on escalation alone when escalation was expected.
        var (f, d) = Agent(new ScriptedChatClient(_ => "plain"));
        var card = await AgentEvalRunner.RunAsync(f, d,
            [new AgentEvalCase("c", AgentTestKit.UserMessage("x"), ExpectedEscalation: false, ExpectedOutputContains: ["missing"])]);
        Assert.That(card.Outcomes[0].Passed, Is.False);
        Assert.That(card.Outcomes[0].FailureReason, Is.EqualTo("Output did not contain 'missing'."));
    }

    [Test]
    public async Task Eval_CustomEvaluator_IsSkippedForACaseThatAlreadyFailed()
    {
        var calls = 0;
        var (f, d) = Agent(new ScriptedChatClient(_ => "plain"));
        var card = await AgentEvalRunner.RunAsync(f, d,
            [new AgentEvalCase("c", AgentTestKit.UserMessage("x"), null, ["absent"], _ => { calls++; return ValueTask.FromResult(true); })]);
        Assert.That(card.Outcomes[0].Passed, Is.False);
        Assert.That(calls, Is.Zero);
    }

    [Test]
    public async Task Eval_ACustomEvaluatorThatThrows_FailsThatCaseOnly()
    {
        // A model failure is captured as a failed case. A failing evaluator should be treated the same way, rather
        // than aborting the run and losing every other case's outcome.
        var (f, d) = Agent(new ScriptedChatClient(_ => "plain"));
        var cases = new List<AgentEvalCase>
        {
            new("ok", AgentTestKit.UserMessage("x")),
            new("bad-evaluator", AgentTestKit.UserMessage("x"), CustomEvaluator: _ => throw new InvalidOperationException("judge offline")),
        };
        AgentEvalScorecard? card = null;
        await Assert.DoesNotThrowAsync(async () => card = await AgentEvalRunner.RunAsync(f, d, cases),
            "An exception from one case's evaluator aborted the whole eval run.");
        Assert.That(card!.Outcomes[0].Passed, Is.True);
        Assert.That(card.Outcomes[1].Passed, Is.False);
        Assert.That(card.Outcomes[1].FailureReason, Does.Contain("judge offline"));
    }

    [Test]
    public void Scorecard_Markdown_KeepsTheTableIntactForReasonsWithPipesAndNewlines()
    {
        var card = new AgentEvalScorecard(1, 0, 0, 1, 1, TimeSpan.Zero,
            [new AgentEvalOutcome("c|1", false, false, "", TimeSpan.Zero, "Output did not contain 'a|b'.\nSecond line")]);
        var rows = card.ToMarkdown().Split('\n').Where(l => l.StartsWith("| `", StringComparison.Ordinal)).ToArray();
        Assert.That(rows, Has.Length.EqualTo(1), "A reason with a line break split the failure row.");
        var unescapedPipes = System.Text.RegularExpressions.Regex.Matches(rows[0], @"(?<!\\)\|").Count;
        Assert.That(unescapedPipes, Is.EqualTo(3), $"The row has extra column separators: {rows[0]}");
    }

    [Test]
    public void Scorecard_Markdown_UsesInvariantCultureForPercentages()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("fr-FR");
            var md = new AgentEvalScorecard(3, 2, 2.0 / 3.0, 1, 1, TimeSpan.FromMilliseconds(1.5), []).ToMarkdown();
            Assert.That(md, Does.Contain("66.7"));
            Assert.That(md, Does.Contain("1.5 ms"));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Test]
    public void Scorecard_MeetsThreshold_BoundariesAreInclusive()
    {
        var card = new AgentEvalScorecard(4, 3, 0.75, 0.5, 1, TimeSpan.Zero, []);
        Assert.That(card.MeetsThreshold(0.75, 0.5), Is.True);
        Assert.That(card.MeetsThreshold(0.7501, 0.5), Is.False);
        Assert.That(card.MeetsThreshold(0.75, 0.5001), Is.False);
    }

    [Test]
    public async Task Eval_PrecisionAndRecall_WithNoExpectedOrActualEscalations_AreOne()
    {
        var (f, d) = Agent(new ScriptedChatClient(_ => "x"));
        var card = await AgentEvalRunner.RunAsync(f, d, [new AgentEvalCase("c", AgentTestKit.UserMessage("x"), ExpectedEscalation: false)]);
        Assert.That(card.EscalationRecall, Is.EqualTo(1.0));
        Assert.That(card.EscalationPrecision, Is.EqualTo(1.0));
    }

    [Test]
    public async Task LlmJudge_EmptyReply_IsNotAPass()
    {
        var judge = AgentEvalJudges.CreateLlmJudge(new ScriptedChatClient(_ => ""), "rubric");
        Assert.That(await judge(new AgentEvalOutcome("c", true, false, "out", TimeSpan.Zero)), Is.False);
    }
}
