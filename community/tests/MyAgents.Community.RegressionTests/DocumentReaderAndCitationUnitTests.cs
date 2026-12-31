using System.Text;
using MyAgents.Core.Memory;
using MyAgents.Memory;

namespace MyAgents.Tests;

/// <summary>
/// Document readers (HTML, composite, ingest extensions) and citation grounding, both directly and through the
/// retrieval augmentation feature with a scripted model.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class DocumentReaderAndCitationUnitTests
{
    private static MemoryStream Utf8(string text) => new(Encoding.UTF8.GetBytes(text));

    // ================================================================ HtmlDocumentReader

    [TestCase(".html")]
    [TestCase(".HTM")]
    [TestCase(".xhtml")]
    [TestCase("html")]
    [TestCase("page.html")]
    [TestCase("text/html")]
    [TestCase("text/html; charset=utf-8")]
    [TestCase("application/xhtml+xml")]
    public void Html_CanRead_HtmlTypesAndExtensions(string hint) =>
        Assert.That(HtmlDocumentReader.Instance.CanRead(hint), Is.True);

    [TestCase(".md")]
    [TestCase(".txt")]
    [TestCase("application/json")]
    [TestCase("")]
    [TestCase("  ")]
    public void Html_CannotRead_OtherTypes(string hint) =>
        Assert.That(HtmlDocumentReader.Instance.CanRead(hint), Is.False);

    [Test]
    public void Html_TitleIsExtractedDecodedAndCollapsed()
    {
        var doc = HtmlDocumentReader.ParseHtml("<html><head><title>  Fish &amp;\n Chips </title></head><body><p>x</p></body></html>", "s");

        Assert.That(doc.Title, Is.EqualTo("Fish & Chips"));
        Assert.That(doc.Source, Is.EqualTo("s"));
    }

    [Test]
    [Ignore("Defect #118: NormalizeBlankLines removes every paragraph break from HTML output.")]
    public void Html_StructureBecomesMarkdownLikeText()
    {
        const string html = """
            <body>
              <h1>Guide</h1>
              <p>First   paragraph.</p>
              <h3>Part</h3>
              <ul><li>one</li><li>two</li></ul>
              <p>Line<br>break</p>
              <table><tr><td>a</td><td>b</td></tr><tr><td>c</td><td>d</td></tr></table>
            </body>
            """;

        var content = HtmlDocumentReader.ParseHtml(html, "s").Content;

        TestContext.Out.WriteLine(content);
        Assert.That(content, Is.EqualTo("# Guide\n\nFirst paragraph.\n\n### Part\n\n- one\n- two\n\nLine\nbreak\n\na b\nc d"));
    }

    [Test]
    public void Html_ScriptsStylesCommentsAndHeadAreDropped()
    {
        const string html = "<html><head><title>T</title><meta x></head><body>" +
            "<script>var secret = 1;</script><style>p{color:red}</style><!-- hidden --><noscript>nojs</noscript>" +
            "<svg><text>vector</text></svg><p>Visible</p></body></html>";

        var content = HtmlDocumentReader.ParseHtml(html, "s").Content;

        Assert.That(content, Is.EqualTo("Visible"));
    }

    /// <summary>
    /// Observed behaviour: a title outside a head element is used as the title and is also kept in the text,
    /// because only head content is dropped.
    /// </summary>
    [Test]
    public void Html_TitleOutsideHead_IsAlsoKeptInTheText()
    {
        var doc = HtmlDocumentReader.ParseHtml("<title>T</title><p>Body</p>", "s");

        Assert.That(doc.Title, Is.EqualTo("T"));
        Assert.That(doc.Content, Is.EqualTo("T\nBody"));
    }

    [Test]
    public void Html_EntitiesAreDecoded()
    {
        var content = HtmlDocumentReader.ParseHtml("<p>a &lt; b &amp;&amp; c &gt; d &quot;q&quot; &#169;</p>", "s").Content;

        Assert.That(content, Is.EqualTo("a < b && c > d \"q\" ©"));
    }

    [Test]
    public void Html_NoTitle_GivesNullTitle_AndEmptyHtmlGivesEmptyContent()
    {
        Assert.That(HtmlDocumentReader.ParseHtml("<p>x</p>", "s").Title, Is.Null);
        Assert.That(HtmlDocumentReader.ParseHtml("<title>   </title>", "s").Title, Is.Null);
        Assert.That(HtmlDocumentReader.ParseHtml("", "s").Content, Is.Empty);
    }

    [Test]
    public void Html_UnclosedTagsAndCommentsDoNotHangOrThrow()
    {
        Assert.That(HtmlDocumentReader.ParseHtml("<p>start <b", "s").Content, Is.EqualTo("start"));
        Assert.That(HtmlDocumentReader.ParseHtml("<p>keep</p><!-- never closed <p>lost</p>", "s").Content, Is.EqualTo("keep"));
        Assert.That(HtmlDocumentReader.ParseHtml("<p>keep</p><script>never closed", "s").Content, Is.EqualTo("keep"));
    }

    [Test]
    public void Html_MetadataIsPassedThrough()
    {
        var metadata = new Dictionary<string, string> { ["team"] = "docs" };

        Assert.That(HtmlDocumentReader.ParseHtml("<p>x</p>", "s", metadata).Metadata, Is.SameAs(metadata));
    }

    [Test]
    public void Html_InvalidArguments_AreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => HtmlDocumentReader.ParseHtml(null!, "s"));
        Assert.Throws(Is.InstanceOf<ArgumentException>(), () => HtmlDocumentReader.ParseHtml("<p/>", " "));
    }

    [Test]
    public async Task Html_ReadAsync_ReadsTheStream_AndLeavesItOpen()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var stream = Utf8("<head><title>T</title></head><p>Body</p>");

        var doc = await HtmlDocumentReader.Instance.ReadAsync(stream, "s", ".html", cancellationToken: ct);

        Assert.That(doc.Title, Is.EqualTo("T"));
        Assert.That(doc.Content, Is.EqualTo("Body"));
        Assert.That(stream.CanRead, Is.True, "The reader closed the caller's stream.");
    }

    [Test]
    public async Task Html_ReadAsync_NullStream_IsRejected()
    {
        await Assert.ThatAsync(
            async () => await HtmlDocumentReader.Instance.ReadAsync(null!, "s"),
            Throws.InstanceOf<ArgumentNullException>());
    }

    // ================================================================ CompositeDocumentReader

    private sealed class MarkerReader(string extension, string marker) : IDocumentReader
    {
        public int Calls { get; private set; }

        public bool CanRead(string contentTypeOrExtension) =>
            string.Equals(contentTypeOrExtension, extension, StringComparison.OrdinalIgnoreCase);

        public ValueTask<IngestDocument> ReadAsync(Stream content, string source, string? contentTypeOrExtension = null,
            IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult(new IngestDocument(source, marker, Metadata: metadata));
        }
    }

    [TestCase(".md")]
    [TestCase(".markdown")]
    [TestCase(".txt")]
    [TestCase(".json")]
    [TestCase(".jsonl")]
    [TestCase(".csv")]
    [TestCase(".yaml")]
    [TestCase(".cs")]
    [TestCase("text/plain")]
    [TestCase("text/markdown")]
    [TestCase("application/json")]
    [TestCase("application/xml")]
    [TestCase(".html")]
    [TestCase("")]
    public void Composite_CanRead_TextLikeTypes(string hint) =>
        Assert.That(new CompositeDocumentReader().CanRead(hint), Is.True);

    [TestCase(".pdf")]
    [TestCase(".docx")]
    [TestCase(".png")]
    [TestCase("application/octet-stream")]
    [TestCase("image/png")]
    public void Composite_CannotRead_BinaryTypes(string hint) =>
        Assert.That(new CompositeDocumentReader().CanRead(hint), Is.False);

    [Test]
    public async Task Composite_HtmlExtension_UsesTheHtmlReader()
    {
        var ct = TestContext.CurrentContext.CancellationToken;

        var doc = await new CompositeDocumentReader().ReadAsync(Utf8("<head><title>T</title></head><p>Body</p>"), "page.html", cancellationToken: ct);

        Assert.That(doc.Title, Is.EqualTo("T"));
        Assert.That(doc.Content, Is.EqualTo("Body"));
    }

    [TestCase("<!DOCTYPE html><html><head><title>T</title></head><p>Body</p></html>")]
    [TestCase("  \n<html><head><title>T</title></head><p>Body</p></html>")]
    public async Task Composite_DetectsHtml_WhenThereIsNoHint(string text)
    {
        var ct = TestContext.CurrentContext.CancellationToken;

        var doc = await new CompositeDocumentReader().ReadAsync(Utf8(text), "no-extension", cancellationToken: ct);

        Assert.That(doc.Title, Is.EqualTo("T"));
        Assert.That(doc.Content, Is.EqualTo("Body"));
    }

    [Test]
    public async Task Composite_Markdown_KeepsTheTextAndTakesTheFirstH1AsTitle()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        const string md = "\n# Otter notes\n\nOtters use tools.\n";

        var doc = await new CompositeDocumentReader().ReadAsync(Utf8(md), "notes.md", cancellationToken: ct);

        Assert.That(doc.Title, Is.EqualTo("Otter notes"));
        Assert.That(doc.Content, Is.EqualTo(md));
    }

    [TestCase("Intro line\n# Late heading\n")]
    [TestCase("## Second level\n")]
    [TestCase("#NoSpace\n")]
    [TestCase("#   \n")]
    [TestCase("")]
    public async Task Composite_Markdown_WithoutALeadingH1_HasNoTitle(string md)
    {
        var ct = TestContext.CurrentContext.CancellationToken;

        var doc = await new CompositeDocumentReader().ReadAsync(Utf8(md), "notes.md", cancellationToken: ct);

        Assert.That(doc.Title, Is.Null);
    }

    /// <summary>
    /// The README lists a "Markdown front-matter" reader. A YAML front-matter block should supply the title and
    /// metadata and should not stay in the indexed text.
    /// </summary>
    [Test]
    [Ignore("Defect #117: the Markdown front-matter reader listed in the README is not implemented.")]
    public async Task Composite_MarkdownFrontMatter_SuppliesTitleAndMetadata_AndIsStripped()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        const string md = "---\ntitle: Otter notes\nauthor: Sam\n---\n\nOtters use tools.\n";

        var doc = await new CompositeDocumentReader().ReadAsync(Utf8(md), "notes.md", cancellationToken: ct);

        TestContext.Out.WriteLine($"Title={doc.Title ?? "<null>"} Metadata={(doc.Metadata is null ? "<null>" : string.Join(",", doc.Metadata))}\n{doc.Content}");
        Assert.That(doc.Title, Is.EqualTo("Otter notes"), "Front-matter title was not used.");
        Assert.That(doc.Metadata, Is.Not.Null.And.ContainKey("author"), "Front-matter fields were not kept as metadata.");
        Assert.That(doc.Content, Does.Not.Contain("author: Sam"), "The front-matter block stayed in the content.");
    }

    /// <summary>The README lists a JSON reader. A JSON document should be read into text that keeps its values.</summary>
    [Test]
    public async Task Composite_Json_IsReadAsText()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        const string json = """{"name":"otter","habitat":"kelp"}""";

        var doc = await new CompositeDocumentReader().ReadAsync(Utf8(json), "animal.json", cancellationToken: ct);

        TestContext.Out.WriteLine(doc.Content);
        Assert.That(doc.Content, Does.Contain("otter").And.Contain("kelp"));
    }

    [Test]
    public async Task Composite_PlainText_IsKeptVerbatim_WithMetadata()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var metadata = new Dictionary<string, string> { ["k"] = "v" };

        var doc = await new CompositeDocumentReader().ReadAsync(Utf8("  a <b> c  "), "x.txt", metadata: metadata, cancellationToken: ct);

        Assert.That(doc.Content, Is.EqualTo("  a <b> c  "));
        Assert.That(doc.Metadata, Is.SameAs(metadata));
    }

    [Test]
    public async Task Composite_ExplicitHint_OverridesTheSourceExtension()
    {
        var ct = TestContext.CurrentContext.CancellationToken;

        var doc = await new CompositeDocumentReader().ReadAsync(Utf8("<p>Body</p>"), "page.txt", "text/html", cancellationToken: ct);

        Assert.That(doc.Content, Is.EqualTo("Body"));
    }

    [Test]
    public async Task Composite_CustomReader_IsUsedForItsType_AndBeforeTheHtmlReader()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var custom = new MarkerReader(".html", "custom");
        var reader = new CompositeDocumentReader([custom]);

        var doc = await reader.ReadAsync(Utf8("<p>Body</p>"), "page.html", cancellationToken: ct);

        Assert.That(doc.Content, Is.EqualTo("custom"));
        Assert.That(custom.Calls, Is.EqualTo(1));
    }

    [Test]
    public async Task Composite_RegisteredReader_TakesPriorityOverEarlierOnes()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var first = new MarkerReader(".foo", "first");
        var later = new MarkerReader(".foo", "later");
        var reader = new CompositeDocumentReader([first]);
        reader.RegisterReader(later);

        var doc = await reader.ReadAsync(Utf8("x"), "a.foo", cancellationToken: ct);

        Assert.That(doc.Content, Is.EqualTo("later"));
        Assert.That(first.Calls, Is.Zero);
        Assert.That(reader.CanRead(".foo"), Is.True);
    }

    [Test]
    public void Composite_InvalidArguments_AreRejected()
    {
        var reader = new CompositeDocumentReader([null!]);
        Assert.Throws<ArgumentNullException>(() => reader.RegisterReader(null!));
    }

    [Test]
    public async Task Composite_ReadAsync_NullStreamOrBlankSource_IsRejected()
    {
        var reader = new CompositeDocumentReader();
        await Assert.ThatAsync(async () => await reader.ReadAsync(null!, "s"), Throws.InstanceOf<ArgumentNullException>());
        await Assert.ThatAsync(async () => await reader.ReadAsync(Utf8("x"), " "), Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public async Task Composite_ByteOrderMark_IsNotPartOfTheText()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("# Title\nBody")).ToArray();

        var doc = await new CompositeDocumentReader().ReadAsync(new MemoryStream(bytes), "a.md", cancellationToken: ct);

        Assert.That(doc.Title, Is.EqualTo("Title"));
        Assert.That(doc.Content, Does.StartWith("#"));
    }

    // ================================================================ ingest extensions

    private sealed class KnowledgePipeline : IDisposable
    {
        public InMemoryMemoryStore Store { get; } = new();
        public HybridMemoryRetriever Retriever { get; }
        public DefaultDocumentIngestor Ingestor { get; }

        public KnowledgePipeline()
        {
            Retriever = new HybridMemoryRetriever(Store);
            Ingestor = new DefaultDocumentIngestor(Store, hybridRetriever: Retriever);
        }

        public void Dispose() => Retriever.Dispose();
    }

    [Test]
    public async Task IngestStream_Html_StoresCleanTextWithTitleAndSource()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new KnowledgePipeline();

        var result = await kb.Ingestor.IngestStreamAsync("ns", Utf8("<head><title>Otters</title></head><script>x()</script><p>Otters use tools.</p>"), "kb://otters", ".html", cancellationToken: ct);

        Assert.That(result.Chunks, Is.Not.Empty);
        var stored = await kb.Store.SearchAsync("ns", maxResults: 10, cancellationToken: ct);
        var entry = stored.Single();
        Assert.That(entry.Content, Is.EqualTo("Otters use tools."));
        Assert.That(entry.Metadata![DocumentMetadataKeys.Source], Is.EqualTo("kb://otters"));
        Assert.That(entry.Metadata[DocumentMetadataKeys.DocumentTitle], Is.EqualTo("Otters"));
    }

    [Test]
    public async Task IngestStream_UsesTheSuppliedReader()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new KnowledgePipeline();
        var custom = new MarkerReader(".foo", "from custom reader");

        await kb.Ingestor.IngestStreamAsync("ns", Utf8("ignored"), "a.foo", ".foo", reader: custom, cancellationToken: ct);

        var stored = await kb.Store.SearchAsync("ns", maxResults: 10, cancellationToken: ct);
        Assert.That(stored.Single().Content, Is.EqualTo("from custom reader"));
    }

    [Test]
    public async Task IngestStream_ChunkingOptions_AreApplied()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new KnowledgePipeline();
        var text = string.Join(" ", Enumerable.Range(0, 400).Select(i => $"word{i}"));

        var small = await kb.Ingestor.IngestStreamAsync("ns", Utf8(text), "a.txt", chunkingOptions: new TextChunkingOptions(ChunkSize: 200, ChunkOverlap: 0), cancellationToken: ct);
        var large = await kb.Ingestor.IngestStreamAsync("ns2", Utf8(text), "a.txt", chunkingOptions: new TextChunkingOptions(ChunkSize: 4000, ChunkOverlap: 0), cancellationToken: ct);

        Assert.That(small.Chunks.Count, Is.GreaterThan(large.Chunks.Count));
    }

    [Test]
    public async Task IngestFile_UsesTheFileUriAsSource_UnlessOneIsGiven()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new KnowledgePipeline();
        var path = Path.Combine(Path.GetTempPath(), $"myagents-reader-{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(path, "# File title\nOtters use tools.", ct);
        try
        {
            await kb.Ingestor.IngestFileAsync("a", path, cancellationToken: ct);
            await kb.Ingestor.IngestFileAsync("b", path, source: "kb://named", cancellationToken: ct);

            var a = (await kb.Store.SearchAsync("a", maxResults: 10, cancellationToken: ct)).Single();
            var b = (await kb.Store.SearchAsync("b", maxResults: 10, cancellationToken: ct)).Single();
            Assert.That(a.Metadata![DocumentMetadataKeys.Source], Is.EqualTo(new Uri(path).AbsoluteUri));
            Assert.That(a.Metadata[DocumentMetadataKeys.DocumentTitle], Is.EqualTo("File title"));
            Assert.That(b.Metadata![DocumentMetadataKeys.Source], Is.EqualTo("kb://named"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task IngestFile_MissingFile_Throws()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var kb = new KnowledgePipeline();

        await Assert.ThatAsync(
            async () => await kb.Ingestor.IngestFileAsync("ns", Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.txt"), cancellationToken: ct),
            Throws.InstanceOf<FileNotFoundException>());
    }

    [Test]
    public async Task IngestExtensions_InvalidArguments_AreRejected()
    {
        using var kb = new KnowledgePipeline();
        await Assert.ThatAsync(async () => await kb.Ingestor.IngestStreamAsync(" ", Utf8("x"), "s"), Throws.InstanceOf<ArgumentException>());
        await Assert.ThatAsync(async () => await kb.Ingestor.IngestStreamAsync("ns", null!, "s"), Throws.InstanceOf<ArgumentNullException>());
        await Assert.ThatAsync(async () => await kb.Ingestor.IngestStreamAsync("ns", Utf8("x"), " "), Throws.InstanceOf<ArgumentException>());
        await Assert.ThatAsync(async () => await kb.Ingestor.IngestFileAsync("ns", " "), Throws.InstanceOf<ArgumentException>());
        await Assert.ThatAsync(async () => await ((IDocumentIngestor)null!).IngestStreamAsync("ns", Utf8("x"), "s"), Throws.InstanceOf<ArgumentNullException>());
    }

    // ================================================================ CitationGrounder

    private static MemorySearchResult Result(string key, string? source = null, string? title = null, string? chunkIndex = null, string? chunkCount = null, double score = 0.5)
    {
        var metadata = new Dictionary<string, string>();
        if (source is not null) metadata[DocumentMetadataKeys.Source] = source;
        if (title is not null) metadata[DocumentMetadataKeys.DocumentTitle] = title;
        if (chunkIndex is not null) metadata[DocumentMetadataKeys.ChunkIndex] = chunkIndex;
        if (chunkCount is not null) metadata[DocumentMetadataKeys.ChunkCount] = chunkCount;
        return new MemorySearchResult(new MemoryEntry(key, "ns", $"content of {key}", metadata), score, 0, 0, 0, 0);
    }

    private static readonly MemorySearchResult[] Three =
    [
        Result("k1", "kb://one", "One", "0", "2", 0.9),
        Result("k2", "kb://two", null, "1", "2", 0.7),
        Result("k3"),
    ];

    [Test]
    public void Grounder_ValidCitations_MapToTheirResults_WithProvenance()
    {
        var result = CitationGrounder.Evaluate("Otters use tools [1] and eat clams [2].", Three);

        Assert.That(result.IsGrounded, Is.True);
        Assert.That(result.HasInvalidCitations, Is.False);
        Assert.That(result.ProvidedContextCount, Is.EqualTo(3));
        Assert.That(result.CitedSources.Select(c => c.CitationNumber), Is.EqualTo(new[] { 1, 2 }));
        var first = result.CitedSources[0];
        Assert.That(first.Key, Is.EqualTo("k1"));
        Assert.That(first.Source, Is.EqualTo("kb://one"));
        Assert.That(first.Title, Is.EqualTo("One"));
        Assert.That(first.ChunkIndex, Is.EqualTo(0));
        Assert.That(first.ChunkCount, Is.EqualTo(2));
        Assert.That(first.Score, Is.EqualTo(0.9));
        Assert.That(first.Entry, Is.SameAs(Three[0].Entry));
        Assert.That(result.CitedSources[1].Title, Is.Null);
    }

    [Test]
    public void Grounder_OutOfRangeCitations_AreInvalid_AndTheAnswerIsNotGrounded()
    {
        var result = CitationGrounder.Evaluate("Claim [1]. Made up [4]. Zero [0]. Again [4].", Three);

        Assert.That(result.CitedSources.Select(c => c.CitationNumber), Is.EqualTo(new[] { 1 }));
        Assert.That(result.InvalidCitationNumbers, Is.EqualTo(new[] { 4, 0 }));
        Assert.That(result.HasInvalidCitations, Is.True);
        Assert.That(result.IsGrounded, Is.False);
    }

    [Test]
    public void Grounder_RepeatedCitations_AreCountedOnce_InFirstSeenOrder()
    {
        var result = CitationGrounder.Evaluate("[3] then [1] then [3] then [1]", Three);

        Assert.That(result.CitedSources.Select(c => c.CitationNumber), Is.EqualTo(new[] { 3, 1 }));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("No citations at all.")]
    [TestCase("Not markers: [a] [ 1 ] [-1] (1) {1}")]
    public void Grounder_NoValidMarkers_IsNotGrounded(string? text)
    {
        var result = CitationGrounder.Evaluate(text, Three);

        Assert.That(result.CitedSources, Is.Empty);
        Assert.That(result.InvalidCitationNumbers, Is.Empty);
        Assert.That(result.IsGrounded, Is.False);
        Assert.That(result.ProvidedContextCount, Is.EqualTo(3));
    }

    [Test]
    public void Grounder_NoProvidedContext_MakesEveryCitationInvalid()
    {
        var result = CitationGrounder.Evaluate("Claim [1].", []);

        Assert.That(result.InvalidCitationNumbers, Is.EqualTo(new[] { 1 }));
        Assert.That(result.ProvidedContextCount, Is.Zero);
    }

    [Test]
    public void Grounder_HugeNumbers_AreInvalidNotCrashes()
    {
        var result = CitationGrounder.Evaluate("[99999999999999999999] [2147483648] [2]", Three);

        Assert.That(result.CitedSources.Select(c => c.CitationNumber), Is.EqualTo(new[] { 2 }));
        Assert.That(result.InvalidCitationNumbers, Does.Not.Contain(2));
    }

    [Test]
    public void Grounder_MissingOrUnparseableMetadata_GivesNulls()
    {
        var odd = new MemorySearchResult(new MemoryEntry("k", "ns", "c", new Dictionary<string, string>
        {
            [DocumentMetadataKeys.Source] = "  ",
            [DocumentMetadataKeys.ChunkIndex] = "first",
        }), 0.1, 0, 0, 0, 0);
        var bare = new MemorySearchResult(new MemoryEntry("b", "ns", "c"), 0.1, 0, 0, 0, 0);

        var result = CitationGrounder.Evaluate("[1][2]", [odd, bare]);

        Assert.That(result.CitedSources[0].Source, Is.Null);
        Assert.That(result.CitedSources[0].ChunkIndex, Is.Null);
        Assert.That(result.CitedSources[1].Source, Is.Null);
        Assert.That(result.CitedSources[1].Title, Is.Null);
    }

    [Test]
    public void Grounder_NullResults_AreRejected() =>
        Assert.Throws<ArgumentNullException>(() => CitationGrounder.Evaluate("[1]", null!));

    // ================================================================ grounding inside a turn

    private sealed class FixedRetriever(params MemorySearchResult[] results) : IMemoryRetriever
    {
        public ValueTask<IReadOnlyList<MemorySearchResult>> SearchAsync(string ns, MemoryQuery query, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<MemorySearchResult>>(results);
    }

    private static async Task<(string Answer, List<CitationGroundingResult> Evaluations, string Sent)> RunTurnAsync(
        string modelAnswer, bool appendReferences, params MemorySearchResult[] retrieved)
    {
        var evaluations = new List<CitationGroundingResult>();
        var sent = new List<string>();
        var client = ScriptedChatClient.FromMessages(messages => { sent.AddRange(messages.Select(m => m.Text)); return modelAnswer; });
        var options = new RetrievalAugmentationOptions(
            "ns",
            OnCitationsEvaluated: evaluations.Add,
            AppendCitationReferences: appendReferences);
        var session = AgentTestKit.CreateSession(
            client,
            "citations",
            [new ServiceFeature<IMemoryRetriever>(new FixedRetriever(retrieved)), new RetrievalAugmentationFeature(options)]);

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("question"), TestContext.CurrentContext.CancellationToken);
        return (AgentTestKit.AssistantText(result), evaluations, string.Join("\n", sent));
    }

    [Test]
    public async Task Turn_InjectsNumberedContext_AndEvaluatesTheAnswer()
    {
        var (answer, evaluations, sent) = await RunTurnAsync("Otters use tools [1].", appendReferences: false, Three);

        TestContext.Out.WriteLine(sent);
        Assert.That(sent, Does.Contain("[1] source: kb://one | title: One | chunk: 0/2"));
        Assert.That(sent, Does.Contain("[3] source: k3"));
        Assert.That(answer, Is.EqualTo("Otters use tools [1]."), "References were appended although not requested.");
        var evaluation = evaluations.Single();
        Assert.That(evaluation.IsGrounded, Is.True);
        Assert.That(evaluation.ProvidedContextCount, Is.EqualTo(3));
    }

    [Test]
    public async Task Turn_AppendReferences_AddsAFooterForCitedSourcesOnly()
    {
        var (answer, _, _) = await RunTurnAsync("Claim [2]. Other [1].", appendReferences: true, Three);

        TestContext.Out.WriteLine(answer);
        Assert.That(answer, Does.StartWith("Claim [2]. Other [1]."));
        Assert.That(answer, Does.Contain("References:"));
        Assert.That(answer, Does.Contain("- [2] kb://two"));
        Assert.That(answer, Does.Contain("- [1] One (kb://one)"));
        Assert.That(answer, Does.Not.Contain("[3]"));
    }

    [Test]
    public async Task Turn_AppendReferences_WithNoValidCitation_LeavesTheAnswerUnchanged()
    {
        var (answer, evaluations, _) = await RunTurnAsync("Made up [9].", appendReferences: true, Three);

        Assert.That(answer, Is.EqualTo("Made up [9]."));
        Assert.That(evaluations.Single().InvalidCitationNumbers, Is.EqualTo(new[] { 9 }));
    }

    [Test]
    public async Task Turn_NothingRetrieved_SkipsEvaluation()
    {
        var (answer, evaluations, _) = await RunTurnAsync("Answer [1].", appendReferences: true);

        Assert.That(evaluations, Is.Empty);
        Assert.That(answer, Is.EqualTo("Answer [1]."));
    }
}
