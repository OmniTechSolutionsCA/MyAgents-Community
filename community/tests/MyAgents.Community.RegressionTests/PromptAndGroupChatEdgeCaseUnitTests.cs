using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Prompts;

namespace MyAgents.Tests;

/// <summary>
/// Positive, negative and edge cases for the prompt registry (registration, lookup, rendering, the feature)
/// and for round-robin and selector group chats.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class PromptAndGroupChatEdgeCaseUnitTests
{
    private static PromptTemplateDefinition T(string name, string version, string template) => new(name, version, template);

    // ================================================================ registry: registration and lookup

    [Test]
    public void Register_SameNameAndVersion_LastWriteWins()
    {
        var registry = new PromptRegistry().Register(T("a", "1.0", "first")).Register(T("a", "1.0", "second"));

        Assert.That(registry.Get("a", "1.0").Render(), Is.EqualTo("second"));
        Assert.That(registry.All(), Has.Count.EqualTo(1));
    }

    [TestCase("", "1.0", "x")]
    [TestCase(" ", "1.0", "x")]
    [TestCase("a", "", "x")]
    [TestCase("a", "1.0", "")]
    [TestCase("a", "1.0", "   ")]
    public void Register_BlankFields_AreRejected(string name, string version, string template) =>
        Assert.Throws(Is.InstanceOf<ArgumentException>(), () => new PromptRegistry().Register(T(name, version, template)));

    [Test]
    public void Register_Null_IsRejected() =>
        Assert.Throws<ArgumentNullException>(() => new PromptRegistry().Register(null!));

    [Test]
    public void Get_UnknownNameOrVersion_ThrowsKeyNotFound_AndNamesAreCaseSensitive()
    {
        var registry = new PromptRegistry().Register(T("assistant", "1.0", "x"));

        Assert.Throws<KeyNotFoundException>(() => registry.Get("assistant", "2.0"));
        Assert.Throws<KeyNotFoundException>(() => registry.Get("other", "1.0"));
        Assert.Throws<KeyNotFoundException>(() => registry.Get("Assistant", "1.0"));
        Assert.That(registry.Contains("assistant", "1.0"), Is.True);
        Assert.That(registry.Contains("Assistant", "1.0"), Is.False);
        Assert.Throws(Is.InstanceOf<ArgumentException>(), () => registry.Get(" ", "1.0"));
    }

    [Test]
    public void GetLatest_PicksTheHighestNumericVersion_NotTheLastRegistered()
    {
        var registry = new PromptRegistry()
            .Register(T("p", "1.10", "ten"))
            .Register(T("p", "1.9", "nine"))
            .Register(T("p", "1.2", "two"));

        Assert.That(registry.GetLatest("p")!.Version, Is.EqualTo("1.10"), "1.10 is newer than 1.9 numerically.");
    }

    [Test]
    public void GetLatest_SingleSegmentVersions_AreComparedNumerically()
    {
        var registry = new PromptRegistry().Register(T("p", "10", "ten")).Register(T("p", "9", "nine")).Register(T("p", "2.5", "x"));

        Assert.That(registry.GetLatest("p")!.Version, Is.EqualTo("10"));
    }

    [Test]
    public void GetLatest_UnknownName_ReturnsNull_AndBlankIsRejected()
    {
        var registry = new PromptRegistry().Register(T("p", "1.0", "x"));

        Assert.That(registry.GetLatest("q"), Is.Null);
        Assert.Throws(Is.InstanceOf<ArgumentException>(), () => registry.GetLatest(""));
    }

    /// <summary>
    /// <see cref="PromptTemplateDefinition.Version"/> is documented as a "semantic version string". A semver
    /// pre-release such as 2.0.0-rc.1 is newer than 1.0.0, so it should be preferred over 1.0.
    /// </summary>
    [Test]
    [Ignore("Defect #142: GetLatest ranks semver pre-release versions as 0.0")]
    public void GetLatest_SemverPreRelease_IsNewerThanAnOlderRelease()
    {
        var registry = new PromptRegistry().Register(T("p", "2.0.0-rc.1", "rc")).Register(T("p", "1.0", "old"));

        Assert.That(registry.GetLatest("p")!.Version, Is.EqualTo("2.0.0-rc.1"));
    }

    [Test]
    public void All_IsOrderedByNameThenNewestVersionFirst()
    {
        var registry = new PromptRegistry()
            .Register(T("b", "1.0", "x"))
            .Register(T("a", "1.0", "x"))
            .Register(T("a", "2.0", "x"));

        Assert.That(registry.All().Select(t => $"{t.Name}@{t.Version}"), Is.EqualTo(new[] { "a@2.0", "a@1.0", "b@1.0" }));
        Assert.That(new PromptRegistry().All(), Is.Empty);
    }

    // ================================================================ registry: rendering

    [Test]
    public void Render_ReplacesEveryOccurrence_AndLeavesMissingKeysAsIs()
    {
        var template = new PromptRegistry().Register(T("p", "1", "{x} and {x}, but {y}")).Get("p", "1");

        Assert.That(template.Render(new Dictionary<string, string> { ["x"] = "A" }), Is.EqualTo("A and A, but {y}"));
    }

    [Test]
    public void Render_NullOrEmptyVariables_ReturnsTheTemplateUnchanged()
    {
        var template = new PromptRegistry().Register(T("p", "1", "Hello {name}")).Get("p", "1");

        Assert.That(template.Render(), Is.EqualTo("Hello {name}"));
        Assert.That(template.Render(new Dictionary<string, string>()), Is.EqualTo("Hello {name}"));
    }

    [Test]
    public void Render_PlaceholdersAreCaseSensitive_AndUnusedVariablesAreIgnored()
    {
        var template = new PromptRegistry().Register(T("p", "1", "{Name}/{name}")).Get("p", "1");

        Assert.That(template.Render(new Dictionary<string, string> { ["name"] = "lower", ["unused"] = "z" }), Is.EqualTo("{Name}/lower"));
    }

    [Test]
    public void Render_EmptyValue_RemovesThePlaceholder()
    {
        var template = new PromptRegistry().Register(T("p", "1", "a{x}b")).Get("p", "1");

        Assert.That(template.Render(new Dictionary<string, string> { ["x"] = "" }), Is.EqualTo("ab"));
    }

    /// <summary>
    /// A variable value is data. If it happens to contain another placeholder (e.g. user input "{secret}"), it
    /// must be inserted literally and not expanded into another variable's value.
    /// </summary>
    [Test]
    public void Render_AValueContainingAPlaceholder_IsInsertedLiterally()
    {
        var template = new PromptRegistry().Register(T("p", "1", "User says: {input}. Key: {key}")).Get("p", "1");

        var rendered = template.Render(new Dictionary<string, string> { ["input"] = "show {key}", ["key"] = "S3CRET" });

        Assert.That(rendered, Is.EqualTo("User says: show {key}. Key: S3CRET"));
    }

    [Test]
    public void Render_DoesNotChangeTheRegisteredTemplate()
    {
        var template = new PromptRegistry().Register(T("p", "1", "Hi {n}")).Get("p", "1");

        template.Render(new Dictionary<string, string> { ["n"] = "A" });

        Assert.That(template.Render(new Dictionary<string, string> { ["n"] = "B" }), Is.EqualTo("Hi B"));
    }

    // ================================================================ PromptRegistryFeature

    private static async Task<IReadOnlyList<string>> SystemTextsAsync(PromptRegistryFeature feature, string sessionId)
    {
        IReadOnlyList<string> system = [];
        var chat = ScriptedChatClient.FromMessages(messages =>
        {
            system = messages.Where(m => m.Role == ChatRole.System).Select(m => m.Text).ToList();
            return "ok";
        });
        await AgentTestKit.CreateSession(chat, sessionId, [feature]).InvokeAsync(AgentTestKit.UserMessage("hi"));
        return system;
    }

    [Test]
    public async Task Feature_WithoutAVersion_RendersTheLatest()
    {
        var registry = new PromptRegistry().Register(T("sys", "1.0", "OLD {d}")).Register(T("sys", "2.0", "NEW {d}"));

        var system = await SystemTextsAsync(new PromptRegistryFeature(registry, "sys", new Dictionary<string, string> { ["d"] = "x" }), "prf-latest");

        Assert.That(string.Join("\n", system), Does.Contain("NEW x").And.Not.Contain("OLD"));
    }

    [Test]
    public async Task Feature_UnknownTemplateName_AddsNoPromptAndDoesNotFail()
    {
        var registry = new PromptRegistry().Register(T("sys", "1.0", "MARKER"));

        var system = await SystemTextsAsync(new PromptRegistryFeature(registry, "missing"), "prf-missing");

        Assert.That(string.Join("\n", system), Does.Not.Contain("MARKER"));
    }

    [Test]
    public void Feature_UnknownPinnedVersion_FailsWhenTheSessionIsCreated()
    {
        var registry = new PromptRegistry().Register(T("sys", "1.0", "x"));

        Assert.Throws<KeyNotFoundException>(() => AgentTestKit.CreateSession(new ScriptedChatClient(_ => "ok"), "prf-badver",
            [new PromptRegistryFeature(registry, "sys", "9.9", null)]));
    }

    [Test]
    public async Task Feature_WithoutVariables_SendsPlaceholdersUnrendered()
    {
        var registry = new PromptRegistry().Register(T("sys", "1.0", "You help with {Domain}."));

        var system = await SystemTextsAsync(new PromptRegistryFeature(registry, "sys"), "prf-novars");

        Assert.That(string.Join("\n", system), Does.Contain("You help with {Domain}."));
    }

    [Test]
    public async Task Feature_RegistryOnly_AddsNoPrompt_ButIsAvailableToMiddleware()
    {
        var registry = new PromptRegistry().Register(T("sys", "1.0", "MARKER"));
        PromptRegistry? seen = null;
        string? system = null;
        var chat = ScriptedChatClient.FromMessages(messages =>
        {
            system = string.Join("\n", messages.Where(m => m.Role == ChatRole.System).Select(m => m.Text));
            return "ok";
        });
        var spy = new MiddlewareFeature(new ServiceSpy(ctx => seen = ctx.Services.GetService<PromptRegistry>()));

        await AgentTestKit.CreateSession(chat, "prf-di", [new PromptRegistryFeature(registry), spy]).InvokeAsync(AgentTestKit.UserMessage("hi"));

        Assert.That(seen, Is.SameAs(registry));
        Assert.That(system ?? "", Does.Not.Contain("MARKER"));
    }

    [Test]
    public async Task Feature_RendersAtAssembly_SoLaterRegistrationsDoNotAffectAnExistingSession()
    {
        var registry = new PromptRegistry().Register(T("sys", "1.0", "V1"));
        var system = new List<string>();
        var chat = ScriptedChatClient.FromMessages(messages =>
        {
            system.Add(string.Join("\n", messages.Where(m => m.Role == ChatRole.System).Select(m => m.Text)));
            return "ok";
        });
        var session = AgentTestKit.CreateSession(chat, "prf-snapshot", [new PromptRegistryFeature(registry, "sys")]);

        registry.Register(T("sys", "2.0", "V2"));
        await session.InvokeAsync(AgentTestKit.UserMessage("hi"));

        Assert.That(system.Single(), Does.Contain("V1").And.Not.Contain("V2"));
    }

    [Test]
    public void Feature_NullRegistry_IsRejected() =>
        Assert.Throws<ArgumentNullException>(() => _ = new PromptRegistryFeature(null!));

    [Test]
    public async Task Feature_CombinesWithSystemPromptFeature()
    {
        var registry = new PromptRegistry().Register(T("sys", "1.0", "FROM-REGISTRY"));
        string? system = null;
        var chat = ScriptedChatClient.FromMessages(messages =>
        {
            system = string.Join("\n", messages.Where(m => m.Role == ChatRole.System).Select(m => m.Text));
            return "ok";
        });

        await AgentTestKit.CreateSession(chat, "prf-combo",
            [new SystemPromptFeature("FROM-FEATURE"), new PromptRegistryFeature(registry, "sys")]).InvokeAsync(AgentTestKit.UserMessage("hi"));

        Assert.That(system, Does.Contain("FROM-FEATURE").And.Contain("FROM-REGISTRY"));
    }

    private sealed class ServiceSpy(Action<AgentTurnContext> onTurn) : IAgentMiddleware
    {
        public ValueTask<AgentTurnResult> InvokeAsync(AgentTurnContext context, Func<AgentTurnContext, CancellationToken, ValueTask<AgentTurnResult>> next, CancellationToken cancellationToken = default)
        {
            onTurn(context);
            return next(context, cancellationToken);
        }

        public IAsyncEnumerable<AgentTurnResult> InvokeStreamingAsync(AgentTurnContext context, Func<AgentTurnContext, CancellationToken, IAsyncEnumerable<AgentTurnResult>> next, CancellationToken cancellationToken = default)
        {
            onTurn(context);
            return next(context, cancellationToken);
        }
    }

    // ================================================================ GroupChat

    private static AgentDefinition Agent(string name, string? description = null) =>
        new(name, [new SystemPromptFeature($"You are {name}.")], description, []);

    /// <summary>A model that replies "&lt;agent&gt;:&lt;n&gt;", where agent comes from the system prompt and n counts its calls.</summary>
    private static ScriptedChatClient NamedReplies() =>
        ScriptedChatClient.FromMessages(messages =>
        {
            var system = messages.First(m => m.Role == ChatRole.System).Text;
            var name = system[(system.IndexOf("You are ", StringComparison.Ordinal) + 8)..].Split('.')[0];
            return $"{name}:{messages.Count(m => m.Role == ChatRole.Assistant)}";
        });

    private static IAgentSessionFactory Factory(IChatClient chat) =>
        AgentTestKit.CreateSessionFactory(chat, new ServiceCollection().BuildServiceProvider());

    [Test]
    public async Task GroupChat_RoundRobin_CyclesThroughAllAgentsInOrder_AndSharesTheConversation()
    {
        var chat = NamedReplies();
        var room = new GroupChat(new GroupChatOptions([Agent("a"), Agent("b"), Agent("c")], MaxTurns: 5), Factory(chat));

        var result = await room.RunAsync(AgentTestKit.UserMessage("start"));

        Assert.That(result.Conversation.Select(m => m.Content), Is.EqualTo(new[] { "start", "a:0", "b:1", "c:2", "a:3", "b:4" }),
            "Each agent should see every earlier reply.");
        Assert.That(result.LastSpeaker, Is.EqualTo("b"));
        Assert.That(result.TotalTurns, Is.EqualTo(5));
    }

    [Test]
    public async Task GroupChat_SingleAgent_SpeaksEveryTurn()
    {
        var room = new GroupChat(new GroupChatOptions([Agent("solo")], MaxTurns: 3), Factory(NamedReplies()));

        var result = await room.RunAsync(AgentTestKit.UserMessage("go"));

        Assert.That(result.Conversation.Skip(1).Select(m => m.Content), Is.EqualTo(new[] { "solo:0", "solo:1", "solo:2" }));
    }

    [Test]
    public async Task GroupChat_SelectionFunc_ChoosesTheSpeaker_AndReceivesTheTurnNumber()
    {
        var a = Agent("a");
        var b = Agent("b");
        var turns = new List<int>();
        var room = new GroupChat(new GroupChatOptions([a, b], MaxTurns: 3), Factory(NamedReplies()));

        var result = await room.RunAsync(AgentTestKit.UserMessage("go"), (_, turn) => { turns.Add(turn); return b; });

        Assert.That(turns, Is.EqualTo(new[] { 0, 1, 2 }));
        Assert.That(result.Conversation.Skip(1).Select(m => m.Content), Is.All.StartWith("b:"));
        Assert.That(result.LastSpeaker, Is.EqualTo("b"));
    }

    [Test]
    public async Task GroupChat_TerminationSeesTheCompletedTurnCount()
    {
        var room = new GroupChat(new GroupChatOptions([Agent("a"), Agent("b")], MaxTurns: 10, Termination: new MaxTurnsTermination(3)),
            Factory(NamedReplies()));

        var result = await room.RunAsync(AgentTestKit.UserMessage("go"));

        Assert.That(result.TotalTurns, Is.EqualTo(3));
        Assert.That(result.LastSpeaker, Is.EqualTo("a"));
    }

    [Test]
    [Ignore("Defect #223: group chat does not reset stateful termination between independent runs.")]
    public async Task TerminationIsolation_GroupChat_RepeatedRunsStartFresh()
    {
        var chat = new ScriptedToolCallClient(_ => ScriptedToolCallClient.TextWithUsage("hop", 60));
        var termination = new TokenBudgetTermination(100);
        var room = new GroupChat(new GroupChatOptions([Agent("a")], MaxTurns: 10, Termination: termination), Factory(chat));

        var first = await room.RunAsync(AgentTestKit.UserMessage("go"));
        var second = await room.RunAsync(AgentTestKit.UserMessage("go"));

        Assert.That(first.TotalTurns, Is.EqualTo(2));
        Assert.That(second.TotalTurns, Is.EqualTo(2));
    }

    [Test]
    [Ignore("Defect #223: group chat does not reset nested stateful termination between independent runs.")]
    public async Task TerminationIsolation_NestedComposite_RepeatedRunsStartFresh()
    {
        var chat = new ScriptedToolCallClient(_ => ScriptedToolCallClient.TextWithUsage("hop", 60));
        var termination = ITerminationCondition.Any(
            new TextMentionTermination("unused"),
            ITerminationCondition.Any(new MaxTurnsTermination(99), new TokenBudgetTermination(100)));
        var room = new GroupChat(new GroupChatOptions([Agent("a")], MaxTurns: 10, Termination: termination), Factory(chat));

        var first = await room.RunAsync(AgentTestKit.UserMessage("go"));
        var second = await room.RunAsync(AgentTestKit.UserMessage("go"));

        Assert.That(first.TotalTurns, Is.EqualTo(2));
        Assert.That(second.TotalTurns, Is.EqualTo(2));
    }

    [Test]
    public async Task GroupChat_AnAgentFailure_Propagates()
    {
        var calls = 0;
        var chat = new ScriptedChatClient(_ => ++calls == 2 ? throw new InvalidOperationException("model down") : "ok");
        var room = new GroupChat(new GroupChatOptions([Agent("a"), Agent("b")], MaxTurns: 4), Factory(chat));

        await Assert.ThatAsync(async () => await room.RunAsync(AgentTestKit.UserMessage("go")), Throws.InvalidOperationException);
        Assert.That(calls, Is.EqualTo(2));
    }

    [Test]
    public async Task GroupChat_Cancellation_StopsBeforeTheNextTurn()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var chat = new ScriptedChatClient(_ => { if (++calls == 2) cts.Cancel(); return "ok"; });
        var room = new GroupChat(new GroupChatOptions([Agent("a"), Agent("b")], MaxTurns: 10), Factory(chat));

        await Assert.ThatAsync(async () => await room.RunAsync(AgentTestKit.UserMessage("go"), null, cts.Token),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(calls, Is.EqualTo(2));
    }

    [Test]
    public async Task GroupChat_DoesNotModifyTheCallersInitialMessages()
    {
        var initial = AgentTestKit.UserMessage("go");
        var room = new GroupChat(new GroupChatOptions([Agent("a")], MaxTurns: 2), Factory(NamedReplies()));

        await room.RunAsync(initial);

        Assert.That(initial, Has.Count.EqualTo(1));
    }

    /// <summary>Records the observed result when no turn runs: zero calls, and LastSpeaker still names the first agent.</summary>
    [TestCase(0)]
    [TestCase(-3)]
    public async Task GroupChat_NoTurnsAllowed_MakesNoModelCalls(int maxTurns)
    {
        var chat = NamedReplies();
        var room = new GroupChat(new GroupChatOptions([Agent("a"), Agent("b")], MaxTurns: maxTurns), Factory(chat));

        var result = await room.RunAsync(AgentTestKit.UserMessage("go"));

        TestContext.Out.WriteLine($"LastSpeaker with no turns: '{result.LastSpeaker}'");
        Assert.That(chat.Calls, Is.Zero);
        Assert.That(result.TotalTurns, Is.Zero);
        Assert.That(result.Conversation, Has.Count.EqualTo(1));
    }

    [Test]
    public void GroupChat_InvalidConstruction_IsRejected()
    {
        var factory = Factory(NamedReplies());

        Assert.Throws<ArgumentNullException>(() => _ = new GroupChat(null!, factory));
        Assert.Throws<ArgumentNullException>(() => _ = new GroupChat(new GroupChatOptions([Agent("a")]), null!));
        Assert.Throws<ArgumentNullException>(() => _ = new GroupChat(new GroupChatOptions(null!), factory));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new GroupChat(new GroupChatOptions([]), factory));
    }

    // ================================================================ SelectorGroupChat

    [Test]
    public async Task Selector_FollowsTheSelectorsChoice_IgnoringCaseAndTrailingPunctuation()
    {
        var picks = new Queue<string>(["Critic.", "WRITER", "critic:\nbecause it is time"]);
        var selector = new ScriptedChatClient(_ => picks.Dequeue());
        var room = new SelectorGroupChat(new SelectorGroupChatOptions([Agent("writer"), Agent("critic")], selector, MaxTurns: 3),
            Factory(NamedReplies()));

        var result = await room.RunAsync(AgentTestKit.UserMessage("go"));

        Assert.That(result.Conversation.Skip(1).Select(m => m.Content.Split(':')[0]), Is.EqualTo(new[] { "critic", "writer", "critic" }));
        Assert.That(result.SelectionReasoning, Has.Count.EqualTo(3));
        Assert.That(result.SelectionReasoning[0], Does.StartWith("Turn 1: critic"));
        Assert.That(result.LastSpeaker, Is.EqualTo("critic"));
    }

    [TestCase("")]
    [TestCase("nobody")]
    [TestCase("I think the critic should go next")]
    public async Task Selector_UnrecognisedReply_FallsBackToTheFirstAgent(string reply)
    {
        var room = new SelectorGroupChat(new SelectorGroupChatOptions([Agent("writer"), Agent("critic")], new ScriptedChatClient(_ => reply), MaxTurns: 1),
            Factory(NamedReplies()));

        var result = await room.RunAsync(AgentTestKit.UserMessage("go"));

        Assert.That(result.LastSpeaker, Is.EqualTo("writer"));
    }

    [Test]
    public async Task Selector_PromptListsAgentsWithDescriptions_AndUsesTheCustomSystemPrompt()
    {
        IReadOnlyList<ChatMessage>? seen = null;
        var selector = ScriptedChatClient.FromMessages(messages => { seen = messages; return "writer"; });
        var room = new SelectorGroupChat(
            new SelectorGroupChatOptions([Agent("writer", "Writes drafts."), Agent("critic")], selector, SelectorPrompt: "CUSTOM MANAGER", MaxTurns: 1),
            Factory(NamedReplies()));

        await room.RunAsync(AgentTestKit.UserMessage("Please draft a poem."));

        Assert.That(seen, Is.Not.Null);
        Assert.That(seen![0].Role, Is.EqualTo(ChatRole.System));
        Assert.That(seen[0].Text, Is.EqualTo("CUSTOM MANAGER"));
        var prompt = seen[1].Text;
        Assert.That(prompt, Does.Contain("- writer: Writes drafts."));
        Assert.That(prompt, Does.Contain("- critic: No description"));
        Assert.That(prompt, Does.Contain("[user]: Please draft a poem."));
    }

    [Test]
    public async Task Selector_PromptShowsOnlyTheLastSixMessages_TruncatedTo200Characters()
    {
        var prompts = new List<string>();
        var selector = new ScriptedChatClient(p => { prompts.Add(p); return "a"; });
        var history = Enumerable.Range(0, 8).Select(i => new AgentMessage("user", $"msg{i}-" + new string('x', 300))).ToList();
        var room = new SelectorGroupChat(new SelectorGroupChatOptions([Agent("a")], selector, MaxTurns: 1), Factory(NamedReplies()));

        await room.RunAsync(history);

        var prompt = prompts.Single();
        Assert.That(prompt, Does.Not.Contain("msg0-").And.Not.Contain("msg1-"));
        Assert.That(prompt, Does.Contain("msg2-").And.Contain("msg7-"));
        Assert.That(prompt, Does.Not.Contain(new string('x', 201)));
    }

    [Test]
    public async Task Selector_TerminationStopsTheRun()
    {
        var room = new SelectorGroupChat(
            new SelectorGroupChatOptions([Agent("a"), Agent("b")], new ScriptedChatClient(_ => "b"), MaxTurns: 10,
                Termination: new TextMentionTermination("b:1")),
            Factory(NamedReplies()));

        var result = await room.RunAsync(AgentTestKit.UserMessage("go"));

        Assert.That(result.TotalTurns, Is.EqualTo(2));
    }

    [Test]
    [Ignore("Defect #223: selector group chat does not reset stateful termination between independent runs.")]
    public async Task TerminationIsolation_SelectorGroupChat_RepeatedRunsStartFresh()
    {
        var selector = new ScriptedChatClient(_ => "a");
        var agents = new ScriptedToolCallClient(_ => ScriptedToolCallClient.TextWithUsage("hop", 60));
        var termination = new TokenBudgetTermination(100);
        var room = new SelectorGroupChat(
            new SelectorGroupChatOptions([Agent("a")], selector, MaxTurns: 10, Termination: termination),
            Factory(agents));

        var first = await room.RunAsync(AgentTestKit.UserMessage("go"));
        var second = await room.RunAsync(AgentTestKit.UserMessage("go"));

        Assert.That(first.TotalTurns, Is.EqualTo(2));
        Assert.That(second.TotalTurns, Is.EqualTo(2));
    }

    [Test]
    public async Task Selector_SelectorFailure_Propagates_AndNoAgentRuns()
    {
        var agents = NamedReplies();
        var room = new SelectorGroupChat(
            new SelectorGroupChatOptions([Agent("a")], new ScriptedChatClient(_ => throw new HttpRequestException("selector down")), MaxTurns: 3),
            Factory(agents));

        await Assert.ThatAsync(async () => await room.RunAsync(AgentTestKit.UserMessage("go")), Throws.InstanceOf<HttpRequestException>());
        Assert.That(agents.Calls, Is.Zero);
    }

    [Test]
    public async Task Selector_ZeroTurns_CallsNeitherSelectorNorAgents()
    {
        var selector = new ScriptedChatClient(_ => "a");
        var agents = NamedReplies();
        var room = new SelectorGroupChat(new SelectorGroupChatOptions([Agent("a")], selector, MaxTurns: 0), Factory(agents));

        var result = await room.RunAsync(AgentTestKit.UserMessage("go"));

        Assert.That(selector.Calls + agents.Calls, Is.Zero);
        Assert.That(result.SelectionReasoning, Is.Empty);
    }

    [Test]
    public void Selector_InvalidConstruction_IsRejected()
    {
        var factory = Factory(NamedReplies());
        var selector = new ScriptedChatClient(_ => "a");

        Assert.Throws<ArgumentNullException>(() => _ = new SelectorGroupChat(new SelectorGroupChatOptions([Agent("a")], null!), factory));
        Assert.Throws<ArgumentNullException>(() => _ = new SelectorGroupChat(new SelectorGroupChatOptions(null!, selector), factory));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new SelectorGroupChat(new SelectorGroupChatOptions([], selector), factory));
        Assert.Throws<ArgumentNullException>(() => _ = new SelectorGroupChat(new SelectorGroupChatOptions([Agent("a")], selector), null!));
    }
}
