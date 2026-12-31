using System.Text.Json;
using MyAgents.Core.Memory;
using MyAgents.Core.Tools;
using MyAgents.Memory;

namespace MyAgents.Tests;

/// <summary>
/// Knowledge base ingestion, provenance-tagged retrieval, the RAG tools, and the feature's tool registration.
/// Uses the in-memory store with lexical (BM25) retrieval only, so results do not depend on a model.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class KnowledgeBaseUnitTests
{
    private const string Ns = KnowledgeBaseFeature.DefaultNamespace;
    private const string OtterSource = "kb://otters";
    private const string InvoiceSource = "kb://invoices";
    private const string OtterText = "Sea otters use a stone tool to crack shells.";
    private const string InvoiceText = "Invoice totals are due monthly.";

    /// <summary>A store, a lexical retriever over it, and an ingestor that keeps the retriever's index in step.</summary>
    private sealed class Pipeline : IDisposable
    {
        public Pipeline()
        {
            Store = new InMemoryMemoryStore();
            Retriever = new HybridMemoryRetriever(Store);
            Ingestor = new DefaultDocumentIngestor(Store, hybridRetriever: Retriever);
        }

        public InMemoryMemoryStore Store { get; }
        public HybridMemoryRetriever Retriever { get; }
        public DefaultDocumentIngestor Ingestor { get; }

        public void Dispose() => Retriever.Dispose();
    }

    private static async Task<IReadOnlyList<HybridMemorySearchResult>> SearchAsync(Pipeline kb, string query, int max = 5) =>
        await kb.Retriever.SearchHybridAsync(
            Ns,
            new HybridMemoryQuery(query, MaxResults: max),
            TestContext.CurrentContext.CancellationToken);

    [Test]
    public async Task Ingest_ThenSearch_ReturnsTheSourceWithProvenanceMetadata()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new Pipeline();
        await kb.Ingestor.IngestAsync(Ns, new IngestDocument(OtterSource, OtterText, Title: "Otter guide"), ct);
        await kb.Ingestor.IngestAsync(Ns, new IngestDocument(InvoiceSource, InvoiceText, Title: "Billing"), ct);

        var results = await SearchAsync(kb, "otter tool", max: 2);

        Assert.That(results, Is.Not.Empty, "Lexical search returned nothing for 'otter tool'.");
        var top = results[0].Entry;
        Assert.That(top.Metadata, Is.Not.Null, "The stored chunk lost its provenance metadata.");
        Assert.That(top.Metadata![DocumentMetadataKeys.Source], Is.EqualTo(OtterSource));
        Assert.That(top.Metadata[DocumentMetadataKeys.DocumentTitle], Is.EqualTo("Otter guide"));
        Assert.That(top.Metadata[DocumentMetadataKeys.ChunkIndex], Is.EqualTo("0"));
        Assert.That(top.Metadata[DocumentMetadataKeys.ChunkCount], Is.EqualTo("1"));
    }

    [Test]
    public async Task Reingesting_ASource_ReplacesItsPriorChunks()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new Pipeline();

        var first = await kb.Ingestor.IngestAsync(Ns, new IngestDocument(OtterSource, "Sea otters eat crabs."), ct);
        Assert.That(first.ReplacedChunkCount, Is.Zero, "A new source should replace nothing.");

        var second = await kb.Ingestor.IngestAsync(Ns, new IngestDocument(OtterSource, "Sea otters eat clams."), ct);
        Assert.That(second.ReplacedChunkCount, Is.EqualTo(first.Chunks.Count), "The earlier version's chunks were not reported as replaced.");

        // The store must hold only the new version: no stale chunk left behind for the same source.
        var stored = await kb.Store.SearchAsync(Ns, maxResults: int.MaxValue, cancellationToken: ct);
        Assert.That(stored.Select(e => e.Content).ToList(), Is.EqualTo(new[] { "Sea otters eat clams." }),
            "Old chunks were left behind in the store.");

        // Retrieval on a mid-sentence word returns only the new version.
        var hits = await SearchAsync(kb, "otters");
        Assert.That(hits, Is.Not.Empty, "The new version is not retrievable.");
        Assert.That(hits.Select(h => h.Entry.Content).ToList(), Is.All.EqualTo("Sea otters eat clams."),
            "A replaced version is still returned by retrieval.");
    }

    /// <summary>
    /// Defect #112: the BM25 tokenizer treats '.' as a token character (BM25Index.IsTokenChar),
    /// so the final word of a sentence is indexed as "clams." and a bare "clams" query finds nothing.
    /// Observed on the published 2.2.0 package: "clams" returns no hits, "clams." returns the chunk.
    /// </summary>
    [Test]
    [Ignore("Defect #112: BM25 keeps a trailing '.' in the final word of a sentence, so the bare word does not match.")]
    public async Task Lexical_TheFinalWordOfASentence_IsFoundByItself()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new Pipeline();
        await kb.Ingestor.IngestAsync(Ns, new IngestDocument(OtterSource, "Sea otters eat clams."), ct);

        var hits = await SearchAsync(kb, "clams");

        Assert.That(hits.Any(h => h.Entry.Content.Contains("clams")), Is.True,
            "The bare word 'clams' did not find the chunk that ends with it.");
    }

    [Test]
    public async Task BatchIngest_ReturnsPerDocumentResultsInInputOrderWithTotals()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new Pipeline();

        var batch = await kb.Ingestor.IngestBatchAsync(
            Ns,
            [new IngestDocument(OtterSource, OtterText), new IngestDocument(InvoiceSource, InvoiceText)],
            ct);

        Assert.That(batch.Documents.Select(d => d.Source).ToList(), Is.EqualTo(new[] { OtterSource, InvoiceSource }));
        Assert.That(batch.TotalChunks, Is.EqualTo(2));
        Assert.That(batch.TotalChunks, Is.EqualTo(batch.Documents.Sum(d => d.Chunks.Count)));
        Assert.That(batch.TotalReplacedChunks, Is.Zero);
    }

    [Test]
    public async Task LongDocument_IsSplitIntoNumberedChunks_AndDeleteRemovesOnlyThatSource()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new Pipeline();
        const string longText =
            "Otters float on their backs.\n\n" +
            "Sea otters crack shells with a stone tool.\n\n" +
            "They hold hands while they sleep.\n\n" +
            "Kelp forests are their home.";
        var chunking = new TextChunkingOptions(ChunkSize: 60, ChunkOverlap: 0);

        var ingested = await kb.Ingestor.IngestAsync(Ns, new IngestDocument(OtterSource, longText, ChunkingOptions: chunking), ct);
        await kb.Ingestor.IngestAsync(Ns, new IngestDocument(InvoiceSource, InvoiceText), ct);

        var count = ingested.Chunks.Count;
        Assert.That(count, Is.GreaterThan(1), "The document was not split; the chunk-size option had no effect.");
        for (var i = 0; i < count; i++)
        {
            Assert.That(ingested.Chunks[i].Metadata![DocumentMetadataKeys.ChunkIndex], Is.EqualTo(i.ToString()));
            Assert.That(ingested.Chunks[i].Metadata![DocumentMetadataKeys.ChunkCount], Is.EqualTo(count.ToString()));
        }

        var before = await SearchAsync(kb, "otters crack shells");
        Assert.That(before.Any(r => r.Entry.Metadata![DocumentMetadataKeys.Source] == OtterSource), Is.True,
            "Precondition failed: the otter chunks were not retrievable before deletion.");

        var removed = await kb.Ingestor.DeleteDocumentAsync(Ns, OtterSource, ct);
        Assert.That(removed, Is.EqualTo(count));

        var afterOtter = await SearchAsync(kb, "otters crack shells");
        Assert.That(afterOtter.Any(r => r.Entry.Metadata![DocumentMetadataKeys.Source] == OtterSource), Is.False,
            "Deleted chunks are still retrievable.");

        var afterInvoice = await SearchAsync(kb, "invoice totals");
        Assert.That(afterInvoice, Is.Not.Empty, "Deleting one source removed another source's chunks.");
    }

    [Test]
    public async Task SearchTool_ReturnsNumberedCitationsWithSource()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new Pipeline();
        await kb.Ingestor.IngestAsync(Ns, new IngestDocument(OtterSource, OtterText, Title: "Otter guide"), ct);
        var tool = new SearchKnowledgeBaseTool(kb.Retriever, Ns);

        var json = await tool.InvokeAsync("""{"query":"otter tool","max_results":1}""", ct);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.That(root.GetProperty("status").GetString(), Is.EqualTo("success"), json);
        Assert.That(root.GetProperty("count").GetInt32(), Is.EqualTo(1), json);
        var citation = root.GetProperty("citations")[0];
        Assert.That(citation.GetProperty("citation").GetInt32(), Is.EqualTo(1));
        Assert.That(citation.GetProperty("source").GetString(), Is.EqualTo(OtterSource));
        Assert.That(citation.GetProperty("title").GetString(), Is.EqualTo("Otter guide"));
        Assert.That(citation.GetProperty("content").GetString(), Is.EqualTo(OtterText));
    }

    [Test]
    public async Task SearchTool_SourceFilter_RestrictsResultsToThatDocument()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new Pipeline();
        await kb.Ingestor.IngestAsync(Ns, new IngestDocument(OtterSource, OtterText), ct);
        await kb.Ingestor.IngestAsync(Ns, new IngestDocument(InvoiceSource, InvoiceText), ct);
        var tool = new SearchKnowledgeBaseTool(kb.Retriever, Ns);

        var unfiltered = JsonDocument.Parse(await tool.InvokeAsync("""{"query":"otter tool"}""", ct));
        Assert.That(unfiltered.RootElement.GetProperty("count").GetInt32(), Is.GreaterThan(0),
            "Precondition failed: the unfiltered search found nothing.");

        var filtered = JsonDocument.Parse(await tool.InvokeAsync(
            """{"query":"otter tool","source":"kb://invoices"}""", ct));
        Assert.That(filtered.RootElement.GetProperty("count").GetInt32(), Is.Zero,
            "The source filter did not exclude the otter document.");
    }

    [Test]
    public async Task SearchTool_RejectsAMissingQuery()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new Pipeline();
        var tool = new SearchKnowledgeBaseTool(kb.Retriever, Ns);

        using var doc = JsonDocument.Parse(await tool.InvokeAsync("{}", ct));

        Assert.That(doc.RootElement.GetProperty("status").GetString(), Is.EqualTo("error"));
        Assert.That(doc.RootElement.GetProperty("error").GetString(), Does.Contain("query"));
    }

    [Test]
    public async Task IngestTool_RejectsMissingContent_AndAcceptsAValidDocumentThatIsThenSearchable()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new Pipeline();
        var ingest = new IngestDocumentTool(kb.Ingestor, Ns);
        var search = new SearchKnowledgeBaseTool(kb.Retriever, Ns);

        using (var rejected = JsonDocument.Parse(await ingest.InvokeAsync("""{"source":"kb://weather"}""", ct)))
        {
            Assert.That(rejected.RootElement.GetProperty("status").GetString(), Is.EqualTo("error"));
        }

        using (var accepted = JsonDocument.Parse(await ingest.InvokeAsync(
                   """{"source":"kb://weather","content":"Paris weather is sunny today.","title":"Weather note"}""", ct)))
        {
            Assert.That(accepted.RootElement.GetProperty("status").GetString(), Is.EqualTo("success"));
            Assert.That(accepted.RootElement.GetProperty("chunk_count").GetInt32(), Is.EqualTo(1));
            Assert.That(accepted.RootElement.GetProperty("replaced_chunk_count").GetInt32(), Is.Zero);
        }

        using var found = JsonDocument.Parse(await search.InvokeAsync("""{"query":"paris weather"}""", ct));
        var citation = found.RootElement.GetProperty("citations")[0];
        Assert.That(citation.GetProperty("source").GetString(), Is.EqualTo("kb://weather"));
        Assert.That(citation.GetProperty("title").GetString(), Is.EqualTo("Weather note"));
    }

    [Test]
    public async Task Feature_WithoutIngestor_OffersSearchOnly()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new Pipeline();
        var client = new RequestRecordingChatClient(new ScriptedChatClient(_ => "ok"));
        var session = AgentTestKit.CreateSession(client, "kb-readonly", [new KnowledgeBaseFeature(kb.Retriever)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct);

        var offered = client.ToolNamesPerCall.Single();
        TestContext.Out.WriteLine($"Tools offered: {string.Join(", ", offered)}");
        Assert.That(offered, Does.Contain("search_knowledge_base"));
        Assert.That(offered, Does.Not.Contain("ingest_knowledge_document"));
    }

    [Test]
    public async Task Feature_WithIngestor_OffersSearchAndIngest()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new Pipeline();
        var client = new RequestRecordingChatClient(new ScriptedChatClient(_ => "ok"));
        var session = AgentTestKit.CreateSession(
            client,
            "kb-readwrite",
            [new KnowledgeBaseFeature(kb.Retriever, kb.Ingestor)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct);

        var offered = client.ToolNamesPerCall.Single();
        TestContext.Out.WriteLine($"Tools offered: {string.Join(", ", offered)}");
        Assert.That(offered, Does.Contain("search_knowledge_base"));
        Assert.That(offered, Does.Contain("ingest_knowledge_document"));
    }

    [Test]
    public async Task Agent_GroundsItsReplyInASearchResult_ViaTheKnowledgeBaseTool()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new Pipeline();
        await kb.Ingestor.IngestAsync(Ns, new IngestDocument(OtterSource, OtterText), ct);

        // A scripted model: on its first call it requests the search tool; once a tool result naming the source is in
        // the conversation it answers using that source. The question does not name the source, so the source can only
        // reach the reply through the tool call.
        var model = new ScriptedToolCallClient(messages =>
        {
            var toolResults = ScriptedToolCallClient.ToolResultTexts(messages);
            if (toolResults.Any(t => t.Contains(OtterSource) && t.Contains("citations")))
            {
                return ScriptedToolCallClient.Text($"Sea otters use a stone tool [1]. Source: {OtterSource}");
            }

            return ScriptedToolCallClient.ToolCall(
                "kb-1",
                "search_knowledge_base",
                new Dictionary<string, object?> { ["query"] = "otter tool" });
        });
        var session = AgentTestKit.CreateSession(model, "kb-grounded", [new KnowledgeBaseFeature(kb.Retriever)]);

        var result = await session.InvokeAsync(
            AgentTestKit.UserMessage("Which tool do sea otters use? Answer with a citation."),
            ct);

        var reply = AgentTestKit.AssistantText(result);
        TestContext.Out.WriteLine($"Model calls: {model.Calls}. Reply: {reply}");
        Assert.That(model.Calls, Is.EqualTo(2), "Expected one call that requested the tool and one that answered.");
        Assert.That(
            ScriptedToolCallClient.ToolResultTexts(model.Requests[1]).Any(t => t.Contains(OtterSource)),
            Is.True,
            "The tool result did not reach the model on its second call.");
        Assert.That(reply, Does.Contain(OtterSource), "The reply does not cite the source returned by the tool.");
        Assert.That(reply, Does.Contain("[1]"));
    }
}
