using System.IO.Pipelines;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MyAgents.Core;
using MyAgents.Core.Prompts;
using MyAgents.Core.Tools;
using MyAgents.Mcp;

namespace MyAgents.Tests;

/// <summary>
/// MCP prompts, resources, hot reload, skill discovery and the dynamic tool catalog, against a real MCP server
/// in the same process over stream pipes. The server's tool list can change while it runs.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class McpPromptsResourcesAndHotReloadUnitTests
{
    /// <summary>An MCP server with prompts, resources and a mutable tool collection, over in-memory pipes.</summary>
    private sealed class RichMcpServer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly List<(Pipe In, Pipe Out, Task Run)> _connections = [];

        public McpServerPrimitiveCollection<McpServerTool> Tools { get; } = new();
        public McpServerPrimitiveCollection<McpServerPrompt> Prompts { get; } = new();
        public McpServerResourceCollection Resources { get; } = new();

        public RichMcpServer WithTool(string name, string answer)
        {
            Tools.Add(McpServerTool.Create((string message) => answer, new McpServerToolCreateOptions { Name = name }));
            return this;
        }

        public RichMcpServer WithPrompt(string name, string text, string? description = null)
        {
            Prompts.Add(McpServerPrompt.Create(() => text, new McpServerPromptCreateOptions { Name = name, Description = description }));
            return this;
        }

        public RichMcpServer WithArgumentPrompt(string name)
        {
            Prompts.Add(McpServerPrompt.Create((string topic) => $"Explain {topic}.", new McpServerPromptCreateOptions { Name = name }));
            return this;
        }

        public RichMcpServer WithResource(string uri, string text, string name)
        {
            Resources.Add(McpServerResource.Create(() => text, new McpServerResourceCreateOptions
            {
                UriTemplate = uri,
                Name = name,
                MimeType = "text/plain",
            }));
            return this;
        }

        /// <summary>Opens a new connection to the server. Each call starts a separate server session on the same collections.</summary>
        public IClientTransport Connect()
        {
            var toServer = new Pipe();
            var toClient = new Pipe();
            var options = new McpServerOptions
            {
                ServerInfo = new Implementation { Name = "rich", Version = "1.0" },
                ToolCollection = Tools,
                PromptCollection = Prompts,
                ResourceCollection = Resources,
            };
            var run = Task.Run(async () =>
            {
                await using var server = McpServer.Create(
                    new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()),
                    options);
                await server.RunAsync(_stop.Token);
            });
            _connections.Add((toServer, toClient, run));
            return new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream());
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            foreach (var (input, output, run) in _connections)
            {
                input.Writer.Complete();
                output.Writer.Complete();
                try
                {
                    await run;
                }
                catch (OperationCanceledException)
                {
                    // Expected when the server is stopped.
                }
            }

            _stop.Dispose();
        }
    }

    /// <summary>A transport whose connection attempt always fails.</summary>
    private sealed class FailingTransport : IClientTransport
    {
        public string Name => "failing";

        public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default) =>
            throw new IOException("connection refused");
    }

    private sealed class NamedTool(string name) : ITool
    {
        public string Name => name;
        public string? Description => null;
        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(name);
    }

    private static async Task<AgentAssembly> ContributeAsync(McpFeature feature, CancellationToken ct)
    {
        var assembly = new AgentAssembly();
        await feature.ContributeAsync(assembly, ct);
        return assembly;
    }

    private static IMcpSessionContext ContextOf(AgentAssembly assembly) =>
        (IMcpSessionContext)assembly.SessionServices[typeof(IMcpSessionContext)];

    private static ITool ToolNamed(AgentAssembly assembly, string name) =>
        assembly.Tools.Build().Single(t => t.Name == name);

    // ---------------------------------------------------------------- session context

    [Test]
    public async Task SessionContext_IsRegistered_AndListsTheAllowedTools()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithTool("alpha", "a").WithTool("beta", "b");

        var assembly = await ContributeAsync(
            new McpFeature(server.Connect(), new McpFeatureOptions(AllowedToolNames: new HashSet<string> { "alpha" })), ct);

        var tools = await ContextOf(assembly).ListToolsAsync(ct);
        Assert.That(tools.Select(t => t.Name), Is.EqualTo(new[] { "alpha" }));
    }

    /// <summary>
    /// Control: the same server queried with the MCP SDK client directly. If this passes while the MyAgents
    /// session context returns nothing, the fault is in MyAgents, not in the test server.
    /// </summary>
    [Test]
    public async Task Control_TheSdkClientSeesThePromptsAndResources()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer()
            .WithPrompt("greeting", "Say hello.")
            .WithResource("test://notes/readme", "Read me.", "readme");
        await using var client = await McpClient.CreateAsync(server.Connect(), cancellationToken: ct);

        var prompts = await client.ListPromptsAsync(cancellationToken: ct);
        var resources = await client.ListResourcesAsync(cancellationToken: ct);
        var read = await client.ReadResourceAsync("test://notes/readme", cancellationToken: ct);

        var listPrompts = client.GetType().GetMethods().First(m => m.Name == "ListPromptsAsync");
        var readResource = client.GetType().GetMethods().First(m => m.Name == "ReadResourceAsync");
        TestContext.Out.WriteLine($"First ListPromptsAsync by reflection: ({string.Join(", ", listPrompts.GetParameters().Select(p => p.ParameterType.Name))}) -> {listPrompts.ReturnType.Name}");
        TestContext.Out.WriteLine($"First ReadResourceAsync by reflection: ({string.Join(", ", readResource.GetParameters().Select(p => p.ParameterType.Name))})");

        Assert.That(prompts.Select(p => p.Name), Is.EqualTo(new[] { "greeting" }));
        Assert.That(resources.Select(r => r.Uri), Is.EqualTo(new[] { "test://notes/readme" }));
        Assert.That(read.Contents.OfType<TextResourceContents>().Single().Text, Is.EqualTo("Read me."));
    }

    // ---------------------------------------------------------------- prompts

    [Test]
    public async Task ListPrompts_ReturnsEveryServerPrompt_WithItsArguments()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer()
            .WithPrompt("greeting", "Say hello.", "A greeting")
            .WithArgumentPrompt("explain");

        var assembly = await ContributeAsync(new McpFeature(server.Connect()), ct);
        var prompts = await ContextOf(assembly).ListPromptsAsync(ct);

        TestContext.Out.WriteLine(JsonSerializer.Serialize(prompts));
        Assert.That(prompts.Select(p => p.Name), Is.EquivalentTo(new[] { "greeting", "explain" }));
        var greeting = prompts.Single(p => p.Name == "greeting");
        Assert.That(greeting.Description, Is.EqualTo("A greeting"));
        Assert.That(prompts.Single(p => p.Name == "explain").Arguments, Is.EqualTo(new[] { "topic" }));
    }

    [Test]
    public async Task ResolvePrompt_SubstitutesArguments_AndTagsTheRole()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithArgumentPrompt("explain");

        var assembly = await ContributeAsync(new McpFeature(server.Connect()), ct);
        var resolved = await ContextOf(assembly).ResolvePromptAsync(
            "explain", new Dictionary<string, string> { ["topic"] = "tides" }, ct);

        TestContext.Out.WriteLine(resolved?.Content);
        Assert.That(resolved, Is.Not.Null);
        Assert.That(resolved!.Name, Is.EqualTo("explain"));
        Assert.That(resolved.Content, Does.Contain("Explain tides."));
        Assert.That(resolved.Content, Does.StartWith("[user]").IgnoreCase);
    }

    [Test]
    public async Task ResolvePrompt_UnknownName_Fails()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithPrompt("greeting", "Say hello.");

        var assembly = await ContributeAsync(new McpFeature(server.Connect()), ct);
        var context = ContextOf(assembly);

        Exception? error = null;
        McpPromptResolution? resolved = null;
        try
        {
            resolved = await context.ResolvePromptAsync("no-such-prompt", cancellationToken: ct);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        TestContext.Out.WriteLine($"resolved={resolved?.Content ?? "<null>"} error={error?.GetType().Name}: {error?.Message}");
        Assert.That(resolved is null || error is not null, Is.True, "An unknown prompt resolved to content.");
    }

    [Test]
    public async Task ResolvePrompt_BlankName_IsRejected()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithPrompt("greeting", "Say hello.");
        var assembly = await ContributeAsync(new McpFeature(server.Connect()), ct);

        await Assert.ThatAsync(
            async () => await ContextOf(assembly).ResolvePromptAsync(" ", cancellationToken: ct),
            Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public async Task ImportPrompts_RegistersArgumentFreePrompts_InThePromptRegistry()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithPrompt("greeting", "Say hello.", "A greeting");

        var assembly = await ContributeAsync(new McpFeature(server.Connect(), new McpFeatureOptions(ImportPrompts: true)), ct);

        Assert.That(assembly.PromptRegistry, Is.Not.Null);
        Assert.That(assembly.PromptRegistry!.Contains("greeting", "1.0"), Is.True);
        Assert.That(assembly.PromptRegistry.Get("greeting", "1.0").Render(), Does.Contain("Say hello."));
    }

    [Test]
    public async Task ImportPrompts_Off_LeavesThePromptRegistryAlone()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithPrompt("greeting", "Say hello.");

        var assembly = await ContributeAsync(new McpFeature(server.Connect()), ct);

        Assert.That(assembly.PromptRegistry, Is.Null);
    }

    [Test]
    public async Task ImportPrompts_KeepsAnExistingRegistry_AndAddsToIt()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithPrompt("greeting", "Say hello.");
        var existing = new PromptRegistry().Register(new PromptTemplateDefinition("local", "1.0", "Local text."));
        var assembly = new AgentAssembly { PromptRegistry = existing };

        await new McpFeature(server.Connect(), new McpFeatureOptions(ImportPrompts: true)).ContributeAsync(assembly, ct);

        Assert.That(assembly.PromptRegistry, Is.SameAs(existing));
        Assert.That(existing.Contains("local", "1.0"), Is.True);
        Assert.That(existing.Contains("greeting", "1.0"), Is.True);
    }

    [Test]
    public async Task ImportPrompts_WithAServerThatHasNoPrompts_RegistersNothing()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithTool("alpha", "a");

        var assembly = await ContributeAsync(new McpFeature(server.Connect(), new McpFeatureOptions(ImportPrompts: true)), ct);

        Assert.That(assembly.PromptRegistry?.All() ?? [], Is.Empty);
    }

    // ---------------------------------------------------------------- resources

    [Test]
    public async Task ResourceTools_AreOnlyAddedWhenRequested()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithResource("test://notes/readme", "Read me.", "readme");

        var plain = await ContributeAsync(new McpFeature(server.Connect()), ct);
        var withResources = await ContributeAsync(new McpFeature(server.Connect(), new McpFeatureOptions(ExposeResourceTools: true)), ct);

        Assert.That(plain.Tools.Build().Select(t => t.Name), Has.None.StartsWith("mcp_"));
        Assert.That(withResources.Tools.Build().Select(t => t.Name), Is.SupersetOf(new[] { "mcp_list_resources", "mcp_read_resource" }));
    }

    [Test]
    public async Task ListResources_ReturnsEveryResource_WithItsMetadata()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer()
            .WithResource("test://notes/readme", "Read me.", "readme")
            .WithResource("test://notes/todo", "Do things.", "todo");

        var assembly = await ContributeAsync(new McpFeature(server.Connect(), new McpFeatureOptions(ExposeResourceTools: true)), ct);
        var json = await ToolNamed(assembly, "mcp_list_resources").InvokeAsync("{}", ct);

        TestContext.Out.WriteLine(json);
        var listed = JsonSerializer.Deserialize<List<McpResourceDescriptor>>(json)!;
        Assert.That(listed.Select(r => r.Uri), Is.EquivalentTo(new[] { "test://notes/readme", "test://notes/todo" }));
        var readme = listed.Single(r => r.Uri == "test://notes/readme");
        Assert.That(readme.Reference, Is.EqualTo("test://notes/readme"), "An unprefixed server's reference should be the bare URI.");
        Assert.That(readme.Name, Is.EqualTo("readme"));
        Assert.That(readme.MimeType, Is.EqualTo("text/plain"));
    }

    [Test]
    public async Task ReadResourceTool_ReturnsTheResourceText()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithResource("test://notes/readme", "Read me.", "readme");

        var assembly = await ContributeAsync(new McpFeature(server.Connect(), new McpFeatureOptions(ExposeResourceTools: true)), ct);
        var json = await ToolNamed(assembly, "mcp_read_resource").InvokeAsync("""{"reference":"test://notes/readme"}""", ct);

        TestContext.Out.WriteLine(json);
        using var doc = JsonDocument.Parse(json);
        Assert.That(doc.RootElement.GetProperty("reference").GetString(), Is.EqualTo("test://notes/readme"));
        Assert.That(doc.RootElement.GetProperty("content").GetString(), Is.EqualTo("Read me."));
    }

    [TestCase("{}")]
    [TestCase("""{"reference":""}""")]
    [TestCase("""{"reference":"   "}""")]
    public async Task ReadResourceTool_WithoutAReference_Fails(string arguments)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithResource("test://notes/readme", "Read me.", "readme");
        var assembly = await ContributeAsync(new McpFeature(server.Connect(), new McpFeatureOptions(ExposeResourceTools: true)), ct);

        await Assert.ThatAsync(
            async () => await ToolNamed(assembly, "mcp_read_resource").InvokeAsync(arguments, ct),
            Throws.InstanceOf<InvalidOperationException>().With.Message.Contains("reference"));
    }

    [Test]
    public async Task ReadResourceTool_UnknownResource_Fails()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithResource("test://notes/readme", "Read me.", "readme");
        var assembly = await ContributeAsync(new McpFeature(server.Connect(), new McpFeatureOptions(ExposeResourceTools: true)), ct);

        // Must fail because the resource does not exist, not because the call could not be made at all.
        await Assert.ThatAsync(
            async () => await ToolNamed(assembly, "mcp_read_resource").InvokeAsync("""{"reference":"test://notes/missing"}""", ct),
            Throws.InstanceOf<ModelContextProtocol.McpException>().Or.InstanceOf<InvalidOperationException>());
    }

    [Test]
    public async Task ListResources_ServerWithNoResources_ReturnsAnEmptyList()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithTool("alpha", "a");
        var assembly = await ContributeAsync(new McpFeature(server.Connect(), new McpFeatureOptions(ExposeResourceTools: true)), ct);

        var json = await ToolNamed(assembly, "mcp_list_resources").InvokeAsync("{}", ct);

        Assert.That(JsonSerializer.Deserialize<List<McpResourceDescriptor>>(json), Is.Empty);
    }

    // ---------------------------------------------------------------- dynamic tool catalog

    [Test]
    public void Catalog_HoldsStaticAndDynamicTools_AndLooksThemUpIgnoringCase()
    {
        var catalog = new DynamicToolCatalog([new NamedTool("static_one")]);
        catalog.SetDynamicTools("srv", [new NamedTool("srv_dyn")]);

        Assert.That(catalog.Tools.Select(t => t.Name), Is.EquivalentTo(new[] { "static_one", "srv_dyn" }));
        Assert.That(catalog.TryGet("SRV_DYN", out var found), Is.True);
        Assert.That(found.Name, Is.EqualTo("srv_dyn"));
    }

    [Test]
    public void Catalog_SetDynamicTools_ReplacesTheSourceGroup()
    {
        var catalog = new DynamicToolCatalog();
        catalog.SetDynamicTools("srv", [new NamedTool("a"), new NamedTool("b")]);
        catalog.SetDynamicTools("srv", [new NamedTool("c")]);

        Assert.That(catalog.Tools.Select(t => t.Name), Is.EqualTo(new[] { "c" }));
        Assert.That(catalog.TryGet("a", out _), Is.False);
    }

    [Test]
    public void Catalog_RemoveDynamicTools_RemovesOnlyThatSource_AndReportsWhetherItExisted()
    {
        var catalog = new DynamicToolCatalog([new NamedTool("static_one")]);
        catalog.SetDynamicTools("one", [new NamedTool("x")]);
        catalog.SetDynamicTools("two", [new NamedTool("y")]);

        Assert.That(catalog.RemoveDynamicTools("one"), Is.True);
        Assert.That(catalog.RemoveDynamicTools("one"), Is.False);
        Assert.That(catalog.Tools.Select(t => t.Name), Is.EquivalentTo(new[] { "static_one", "y" }));
    }

    [Test]
    public void Catalog_RaisesCatalogChanged_OnlyWhenSomethingChanged()
    {
        var catalog = new DynamicToolCatalog();
        var raised = 0;
        catalog.CatalogChanged += (_, _) => raised++;

        catalog.SetDynamicTools("srv", [new NamedTool("a")]);
        catalog.RegisterStaticTool(new NamedTool("s"));
        catalog.RemoveDynamicTools("srv");
        catalog.RemoveDynamicTools("srv");

        Assert.That(raised, Is.EqualTo(3));
    }

    [Test]
    public void Catalog_DuplicateNamesInOneSource_AreRejected_AndTheCatalogIsUnchanged()
    {
        var catalog = new DynamicToolCatalog();
        catalog.SetDynamicTools("srv", [new NamedTool("keep")]);

        Assert.Throws<ArgumentException>(() => catalog.SetDynamicTools("srv", [new NamedTool("dup"), new NamedTool("DUP")]));
        Assert.That(catalog.Tools.Select(t => t.Name), Is.EqualTo(new[] { "keep" }));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" ")]
    public void Catalog_BlankNames_AreRejectedOrNotFound(string? name)
    {
        var catalog = new DynamicToolCatalog([new NamedTool("a")]);

        Assert.That(catalog.TryGet(name!, out _), Is.False);
        Assert.Throws(Is.InstanceOf<ArgumentException>(), () => catalog.SetDynamicTools(name!, []));
        Assert.Throws(Is.InstanceOf<ArgumentException>(), () => catalog.RemoveDynamicTools(name!));
    }

    [Test]
    public void Catalog_StaticToolWins_OverADynamicToolWithTheSameName()
    {
        var staticTool = new NamedTool("same");
        var catalog = new DynamicToolCatalog([staticTool]);
        catalog.SetDynamicTools("srv", [new NamedTool("same")]);

        Assert.That(catalog.TryGet("same", out var found), Is.True);
        Assert.That(found, Is.SameAs(staticTool));
    }

    // ---------------------------------------------------------------- hot reload manager

    [Test]
    public async Task Register_ConnectsAndPublishesPrefixedTools_IntoTheCatalog()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithTool("alpha", "a").WithTool("beta", "b");
        var catalog = new DynamicToolCatalog();
        await using var manager = new McpServerHotReloadManager(catalog);

        var registered = await manager.RegisterServerAsync("srv", server.Connect(), ct);

        Assert.That(registered, Is.True);
        Assert.That(catalog.Tools.Select(t => t.Name), Is.EquivalentTo(new[] { "srv_alpha", "srv_beta" }));
        var info = manager.GetActiveServers().Single();
        Assert.That(info.Name, Is.EqualTo("srv"));
        Assert.That(info.Status, Is.EqualTo(McpServerStatus.Connected));
        Assert.That(info.ToolCount, Is.EqualTo(2));
    }

    [Test]
    public async Task Register_PrefixedTool_CallsTheServer()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithTool("alpha", "alpha-answer");
        var catalog = new DynamicToolCatalog();
        await using var manager = new McpServerHotReloadManager(catalog);
        await manager.RegisterServerAsync("srv", server.Connect(), ct);

        Assert.That(catalog.TryGet("srv_alpha", out var tool), Is.True);
        var result = await tool.InvokeAsync("""{"message":"hi"}""", ct);

        Assert.That(result, Does.Contain("alpha-answer"));
    }

    [Test]
    public async Task Register_DuplicateName_IsRefused_AndKeepsTheFirstServer()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var first = new RichMcpServer().WithTool("alpha", "a");
        await using var second = new RichMcpServer().WithTool("other", "o");
        var catalog = new DynamicToolCatalog();
        await using var manager = new McpServerHotReloadManager(catalog);

        await manager.RegisterServerAsync("srv", first.Connect(), ct);
        var again = await manager.RegisterServerAsync("srv", second.Connect(), ct);

        Assert.That(again, Is.False);
        Assert.That(catalog.Tools.Select(t => t.Name), Is.EqualTo(new[] { "srv_alpha" }));
    }

    [Test]
    public async Task Register_ConnectionFailure_ReturnsFalse_AndListsTheServerAsFaulted()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var catalog = new DynamicToolCatalog();
        await using var manager = new McpServerHotReloadManager(catalog);

        var registered = await manager.RegisterServerAsync("broken", new FailingTransport(), ct);

        Assert.That(registered, Is.False);
        var info = manager.GetActiveServers().Single();
        Assert.That(info.Status, Is.EqualTo(McpServerStatus.Faulted));
        Assert.That(info.ErrorMessage, Does.Contain("connection refused"));
        Assert.That(catalog.Tools, Is.Empty);
    }

    [Test]
    public async Task Register_BlankNameOrNullTransport_IsRejected()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var manager = new McpServerHotReloadManager(new DynamicToolCatalog());

        await Assert.ThatAsync(async () => await manager.RegisterServerAsync(" ", new FailingTransport(), ct), Throws.InstanceOf<ArgumentException>());
        await Assert.ThatAsync(async () => await manager.RegisterServerAsync("x", null!, ct), Throws.InstanceOf<ArgumentNullException>());
    }

    [Test]
    public async Task Reload_ReportsAddedAndRemovedTools_AndUpdatesTheCatalog()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithTool("alpha", "a").WithTool("beta", "b");
        var catalog = new DynamicToolCatalog();
        await using var manager = new McpServerHotReloadManager(catalog);
        await manager.RegisterServerAsync("srv", server.Connect(), ct);

        server.Tools.Remove(server.Tools.Single(t => t.ProtocolTool.Name == "beta"));
        server.WithTool("gamma", "g");
        var result = await manager.ReloadServerAsync("srv", ct);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.PreviousToolCount, Is.EqualTo(2));
        Assert.That(result.NewToolCount, Is.EqualTo(2));
        Assert.That(result.AddedTools, Is.EqualTo(new[] { "srv_gamma" }));
        Assert.That(result.RemovedTools, Is.EqualTo(new[] { "srv_beta" }));
        Assert.That(catalog.Tools.Select(t => t.Name), Is.EquivalentTo(new[] { "srv_alpha", "srv_gamma" }));
    }

    [Test]
    public async Task Reload_WithNoChange_ReportsNothingAddedOrRemoved()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithTool("alpha", "a");
        await using var manager = new McpServerHotReloadManager(new DynamicToolCatalog());
        await manager.RegisterServerAsync("srv", server.Connect(), ct);

        var result = await manager.ReloadServerAsync("srv", ct);

        Assert.That(result.Success, Is.True);
        Assert.That(result.AddedTools, Is.Empty);
        Assert.That(result.RemovedTools, Is.Empty);
    }

    [Test]
    public async Task Reload_UnknownServer_FailsWithAMessage_AndRaisesNoEvent()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var manager = new McpServerHotReloadManager(new DynamicToolCatalog());
        var events = new List<McpServerReloadResult>();
        manager.OnServerReloaded += (_, r) => events.Add(r);

        var result = await manager.ReloadServerAsync("ghost", ct);

        Assert.That(result.Success, Is.False);
        Assert.That(result.ErrorMessage, Is.EqualTo("MCP server 'ghost' is not registered."));
        Assert.That(events, Is.Empty);
    }

    [Test]
    public async Task ReloadAll_ReloadsEveryRegisteredServer()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var one = new RichMcpServer().WithTool("alpha", "a");
        await using var two = new RichMcpServer().WithTool("beta", "b");
        await using var manager = new McpServerHotReloadManager(new DynamicToolCatalog());
        await manager.RegisterServerAsync("one", one.Connect(), ct);
        await manager.RegisterServerAsync("two", two.Connect(), ct);

        var results = await manager.ReloadAllAsync(ct);

        Assert.That(results.Select(r => r.ServerName), Is.EquivalentTo(new[] { "one", "two" }));
        Assert.That(results.All(r => r.Success), Is.True);
    }

    [Test]
    public async Task ReloadAll_WithNoServers_ReturnsAnEmptyList()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var manager = new McpServerHotReloadManager(new DynamicToolCatalog());

        Assert.That(await manager.ReloadAllAsync(ct), Is.Empty);
    }

    [Test]
    public async Task Events_FireForRegisterReloadAndUnregister()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithTool("alpha", "a");
        await using var manager = new McpServerHotReloadManager(new DynamicToolCatalog());
        var events = new List<McpServerReloadResult>();
        manager.OnServerReloaded += (_, r) => events.Add(r);

        await manager.RegisterServerAsync("srv", server.Connect(), ct);
        await manager.ReloadServerAsync("srv", ct);
        await manager.UnregisterServerAsync("srv", ct);

        Assert.That(events, Has.Count.EqualTo(3));
        Assert.That(events[0].AddedTools, Is.EqualTo(new[] { "srv_alpha" }));
        Assert.That(events[2].RemovedTools, Is.EqualTo(new[] { "srv_alpha" }));
        Assert.That(events[2].NewToolCount, Is.Zero);
    }

    [Test]
    public async Task Unregister_RemovesTheServerAndItsTools_AndUnknownNamesReturnFalse()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithTool("alpha", "a");
        var catalog = new DynamicToolCatalog([new NamedTool("static_one")]);
        await using var manager = new McpServerHotReloadManager(catalog);
        await manager.RegisterServerAsync("srv", server.Connect(), ct);

        Assert.That(await manager.UnregisterServerAsync("srv", ct), Is.True);
        Assert.That(await manager.UnregisterServerAsync("srv", ct), Is.False);
        Assert.That(manager.GetActiveServers(), Is.Empty);
        Assert.That(catalog.Tools.Select(t => t.Name), Is.EqualTo(new[] { "static_one" }));
    }

    [Test]
    public async Task Unregister_AFaultedServer_Succeeds()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var manager = new McpServerHotReloadManager(new DynamicToolCatalog());
        await manager.RegisterServerAsync("broken", new FailingTransport(), ct);

        Assert.That(await manager.UnregisterServerAsync("broken", ct), Is.True);
        Assert.That(manager.GetActiveServers(), Is.Empty);
    }

    // ---------------------------------------------------------------- hot reload tools and feature

    [Test]
    public async Task Feature_AddsTheThreeManagementTools_AndRegistersItsServices()
    {
        var catalog = new DynamicToolCatalog();
        await using var manager = new McpServerHotReloadManager(catalog);
        var assembly = new AgentAssembly();

        new McpHotReloadFeature(manager, catalog).Contribute(assembly);

        Assert.That(assembly.Tools.Build().Select(t => t.Name),
            Is.EquivalentTo(new[] { "list_active_mcp_servers", "reload_mcp_servers", "discover_skills" }));
        Assert.That(assembly.SessionServices[typeof(IMcpServerHotReloadManager)], Is.SameAs(manager));
        Assert.That(assembly.SessionServices[typeof(DynamicToolCatalog)], Is.SameAs(catalog));
        Assert.That(assembly.SessionServices.ContainsKey(typeof(ISkillDiscoveryService)), Is.True);
    }

    [Test]
    public void Feature_NullManagerOrCatalog_IsRejected()
    {
        var catalog = new DynamicToolCatalog();
        Assert.Throws<ArgumentNullException>(() => _ = new McpHotReloadFeature(null!, catalog));
        Assert.Throws<ArgumentNullException>(() => _ = new McpHotReloadFeature(new McpServerHotReloadManager(catalog), null!));
    }

    /// <summary>
    /// Whether tools a hot-reloaded server publishes are offered to the model. The feature registers the catalog
    /// only as a session service; this checks what the model actually sees.
    /// </summary>
    [Test]
    public async Task Feature_HotLoadedServerTools_AreOfferedToTheModel()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithTool("alpha", "a");
        var catalog = new DynamicToolCatalog();
        await using var manager = new McpServerHotReloadManager(catalog);
        await manager.RegisterServerAsync("srv", server.Connect(), ct);
        var client = new RequestRecordingChatClient(new ScriptedChatClient(_ => "ok"));
        var session = AgentTestKit.CreateSession(client, "hot-reload-offer", [new McpHotReloadFeature(manager, catalog)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("hello"), ct);

        var offered = client.ToolNamesPerCall.Single();
        TestContext.Out.WriteLine($"Tools offered: {string.Join(", ", offered)}");
        Assert.That(offered, Does.Contain("srv_alpha"), "A tool from a hot-loaded MCP server was not offered to the model.");
    }

    [Test]
    public async Task ListActiveServersTool_ReportsEachServer()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithTool("alpha", "a");
        await using var manager = new McpServerHotReloadManager(new DynamicToolCatalog());
        await manager.RegisterServerAsync("srv", server.Connect(), ct);
        await manager.RegisterServerAsync("broken", new FailingTransport(), ct);

        var json = await new ListActiveMcpServersTool(manager).InvokeAsync("{}", ct);

        TestContext.Out.WriteLine(json);
        using var doc = JsonDocument.Parse(json);
        var byName = doc.RootElement.EnumerateArray().ToDictionary(e => e.GetProperty("Name").GetString()!);
        Assert.That(byName.Keys, Is.EquivalentTo(new[] { "srv", "broken" }));
        Assert.That(byName["srv"].GetProperty("ToolCount").GetInt32(), Is.EqualTo(1));
        Assert.That(byName["broken"].GetProperty("ErrorMessage").GetString(), Does.Contain("connection refused"));
    }

    [Test]
    public async Task ReloadTool_WithAServerName_ReloadsOnlyThatServer()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithTool("alpha", "a");
        await using var manager = new McpServerHotReloadManager(new DynamicToolCatalog());
        await manager.RegisterServerAsync("srv", server.Connect(), ct);
        server.WithTool("beta", "b");

        var json = await new ReloadMcpServerTool(manager).InvokeAsync("""{"server_name":"srv"}""", ct);

        using var doc = JsonDocument.Parse(json);
        Assert.That(doc.RootElement.ValueKind, Is.EqualTo(JsonValueKind.Object));
        Assert.That(doc.RootElement.GetProperty("Success").GetBoolean(), Is.True);
        Assert.That(doc.RootElement.GetProperty("AddedTools")[0].GetString(), Is.EqualTo("srv_beta"));
    }

    [TestCase("{}")]
    [TestCase("")]
    [TestCase("not json")]
    public async Task ReloadTool_WithoutAServerName_ReloadsEveryServer(string arguments)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var server = new RichMcpServer().WithTool("alpha", "a");
        await using var manager = new McpServerHotReloadManager(new DynamicToolCatalog());
        await manager.RegisterServerAsync("srv", server.Connect(), ct);

        var json = await new ReloadMcpServerTool(manager).InvokeAsync(arguments, ct);

        TestContext.Out.WriteLine(json);
        using var doc = JsonDocument.Parse(json);
        Assert.That(doc.RootElement.ValueKind, Is.EqualTo(JsonValueKind.Array));
        Assert.That(doc.RootElement.GetArrayLength(), Is.EqualTo(1));
    }

    [Test]
    public async Task ReloadTool_UnknownServer_ReturnsAFailureResult()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var manager = new McpServerHotReloadManager(new DynamicToolCatalog());

        var json = await new ReloadMcpServerTool(manager).InvokeAsync("""{"server_name":"ghost"}""", ct);

        using var doc = JsonDocument.Parse(json);
        Assert.That(doc.RootElement.GetProperty("Success").GetBoolean(), Is.False);
        Assert.That(doc.RootElement.GetProperty("ErrorMessage").GetString(), Does.Contain("ghost"));
    }

    // ---------------------------------------------------------------- skill discovery

    private static string NewTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "myagents-skills-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Test]
    public async Task DiscoverSkills_ReadsManifests_IncludingSubfolders()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var dir = NewTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.json"), """{"name":"summarize","description":"Summarizes text","tags":["text","nlp"]}""");
            Directory.CreateDirectory(Path.Combine(dir, "nested"));
            File.WriteAllText(Path.Combine(dir, "nested", "b.json"), """{"Name":"translate"}""");

            var skills = await new McpSkillDiscoveryService().DiscoverSkillsAsync(dir, ct);

            Assert.That(skills.Select(s => s.Name), Is.EquivalentTo(new[] { "summarize", "translate" }));
            var summarize = skills.Single(s => s.Name == "summarize");
            Assert.That(summarize.Description, Is.EqualTo("Summarizes text"));
            Assert.That(summarize.Tags, Is.EqualTo(new[] { "text", "nlp" }));
            Assert.That(summarize.SourcePath, Is.EqualTo(Path.Combine(dir, "a.json")));
            var translate = skills.Single(s => s.Name == "translate");
            Assert.That(translate.Description, Is.Empty);
            Assert.That(translate.Tags, Is.Empty);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task DiscoverSkills_SkipsInvalidJson_NamelessManifests_AndNonJsonFiles()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var dir = NewTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(dir, "good.json"), """{"name":"ok"}""");
            File.WriteAllText(Path.Combine(dir, "broken.json"), "{ not json");
            File.WriteAllText(Path.Combine(dir, "nameless.json"), """{"description":"no name"}""");
            File.WriteAllText(Path.Combine(dir, "array.json"), "[1,2,3]");
            File.WriteAllText(Path.Combine(dir, "skill.txt"), """{"name":"ignored"}""");

            var skills = await new McpSkillDiscoveryService().DiscoverSkillsAsync(dir, ct);

            Assert.That(skills.Select(s => s.Name), Is.EqualTo(new[] { "ok" }));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task DiscoverSkills_MissingOrEmptyDirectory_ReturnsNothing()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var dir = NewTempDirectory();
        try
        {
            var service = new McpSkillDiscoveryService();
            Assert.That(await service.DiscoverSkillsAsync(dir, ct), Is.Empty);
            Assert.That(await service.DiscoverSkillsAsync(Path.Combine(dir, "missing"), ct), Is.Empty);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task DiscoverSkills_BlankPath_IsRejected()
    {
        var ct = TestContext.CurrentContext.CancellationToken;

        await Assert.ThatAsync(
            async () => await new McpSkillDiscoveryService().DiscoverSkillsAsync(" ", ct),
            Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public async Task DiscoverSkillsTool_ReturnsTheSkillsAsJson()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var dir = NewTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.json"), """{"name":"summarize"}""");
            var arguments = JsonSerializer.Serialize(new Dictionary<string, string> { ["directory_path"] = dir });

            var json = await new DiscoverSkillsTool(new McpSkillDiscoveryService()).InvokeAsync(arguments, ct);

            using var doc = JsonDocument.Parse(json);
            Assert.That(doc.RootElement.GetArrayLength(), Is.EqualTo(1));
            Assert.That(doc.RootElement[0].GetProperty("Name").GetString(), Is.EqualTo("summarize"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestCase("{}")]
    [TestCase("""{"directory_path":""}""")]
    [TestCase("")]
    [TestCase("not json")]
    public async Task DiscoverSkillsTool_WithoutADirectory_ReturnsAnError(string arguments)
    {
        var ct = TestContext.CurrentContext.CancellationToken;

        var json = await new DiscoverSkillsTool(new McpSkillDiscoveryService()).InvokeAsync(arguments, ct);

        using var doc = JsonDocument.Parse(json);
        Assert.That(doc.RootElement.GetProperty("error").GetString(), Does.Contain("directory_path"));
    }
}
