using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Memory;
using MyAgents.Testing;

namespace MyAgents.Tests;

/// <summary>MyAgents capabilities that run without a model: memory, context window, guardrails and evals.</summary>
[TestFixture]
[Category("Unit")]
public sealed class CapabilityUnitTests
{
    // ---- Memory store ----

    [Test]
    public async Task Memory_SetThenGetReturnsSameContent()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var store = new InMemoryMemoryStore();
        await store.SetAsync(new MemoryEntry("k1", "notes", "The sky is blue.", null, null), ct);

        var entry = await store.GetAsync("notes", "k1", ct);

        Assert.That(entry, Is.Not.Null);
        Assert.That(entry!.Content, Is.EqualTo("The sky is blue."));
    }

    [Test]
    public async Task Memory_SearchReturnsMatchingEntryOnly()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var store = new InMemoryMemoryStore();
        await store.SetAsync(new MemoryEntry("sky", "notes", "The sky is blue.", null, null), ct);
        await store.SetAsync(new MemoryEntry("grass", "notes", "Grass is green.", null, null), ct);

        var results = await store.SearchAsync("notes", "sky", 5, ct);

        Assert.That(results.Select(r => r.Key), Does.Contain("sky"));
        Assert.That(results.Select(r => r.Key), Does.Not.Contain("grass"));
    }

    [Test]
    public async Task Memory_EntriesAreIsolatedByNamespaceAndCanBeDeleted()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var store = new InMemoryMemoryStore();
        await store.SetAsync(new MemoryEntry("k", "a", "in namespace a", null, null), ct);

        Assert.That(await store.GetAsync("b", "k", ct), Is.Null, "Entry leaked into another namespace.");
        Assert.That(await store.GetAsync("a", "k", ct), Is.Not.Null);

        await store.DeleteAsync("a", "k", ct);

        Assert.That(await store.GetAsync("a", "k", ct), Is.Null);
    }

    // ---- Context window ----

    [Test]
    public async Task ContextWindow_SlidingTrimmerKeepsOnlyMostRecentMessages()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var messages = Enumerable.Range(0, 10)
            .Select(i => new AgentMessage("user", $"m{i}", null, null, null, null))
            .ToList();
        var trimmer = new SlidingWindowTrimmer(3);

        var trimmed = await trimmer.TrimAsync(messages, ct);

        Assert.That(trimmed.Select(m => m.Content), Is.EqualTo(new[] { "m7", "m8", "m9" }));
    }

    // ---- Guardrails ----

    [Test]
    public async Task Guardrail_MaxLength_FlagsOnlyOutputOverTheLimit()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var policy = new MaxLengthGuardrailPolicy(5);

        var shortViolation = await policy.EvaluateAsync(
            [new AgentMessage("assistant", "ok", null, null, null, null)], ct);
        var longViolation = await policy.EvaluateAsync(
            [new AgentMessage("assistant", "this reply is far too long", null, null, null, null)], ct);

        Assert.That(shortViolation, Is.Null);
        Assert.That(longViolation, Is.Not.Null);
    }

    [Test]
    public async Task Guardrail_Blocklist_FlagsBlockedPhraseOnly()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var policy = new BlocklistGuardrailPolicy(["forbidden phrase"]);

        var clean = await policy.EvaluateAsync(
            [new AgentMessage("assistant", "a perfectly normal answer", null, null, null, null)], ct);
        var blocked = await policy.EvaluateAsync(
            [new AgentMessage("assistant", "this contains a forbidden phrase", null, null, null, null)], ct);

        Assert.That(clean, Is.Null);
        Assert.That(blocked, Is.Not.Null);
    }

    // ---- Evals (scripted agent, no model) ----

    [Test]
    public async Task Eval_ScorecardPassesWhenReplyContainsExpectedText()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var runtime = new InMemoryAgentRuntime()
            .ForAgent("eval-agent", agent => agent.EnqueueResponse("pong", null, null));
        var factory = new DefaultAgentSessionFactory(runtime, new ServiceCollection().BuildServiceProvider());
        var definition = new AgentDefinition("eval-agent", [], "Scripted eval agent", []);
        var cases = new List<AgentEvalCase>
        {
            new("case-pass", AgentTestKit.UserMessage("ping"), null, ["pong"], null, "expects pong"),
        };

        var scorecard = await AgentEvalRunner.RunAsync(factory, definition, cases, 1, null, ct);

        Assert.That(scorecard.TotalCases, Is.EqualTo(1));
        Assert.That(scorecard.PassedCases, Is.EqualTo(1));
        Assert.That(scorecard.PassRate, Is.EqualTo(1.0));
    }

    [Test]
    public async Task Eval_ScorecardFailsWhenReplyLacksExpectedText()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var runtime = new InMemoryAgentRuntime()
            .ForAgent("eval-agent", agent => agent.EnqueueResponse("hello", null, null));
        var factory = new DefaultAgentSessionFactory(runtime, new ServiceCollection().BuildServiceProvider());
        var definition = new AgentDefinition("eval-agent", [], "Scripted eval agent", []);
        var cases = new List<AgentEvalCase>
        {
            new("case-fail", AgentTestKit.UserMessage("ping"), null, ["pong"], null, "expects pong"),
        };

        var scorecard = await AgentEvalRunner.RunAsync(factory, definition, cases, 1, null, ct);

        Assert.That(scorecard.PassedCases, Is.EqualTo(0));
        Assert.That(scorecard.PassRate, Is.EqualTo(0.0));
    }
}
