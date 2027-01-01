using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Memory;
using MyAgents.Testing;

namespace MyAgents.Tests;

/// <summary>Tenant isolation for memory and runs, and the context window as seen by the model.</summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class TenantAndContextUnitTests
{
    [Test]
    public async Task TenantMemory_EntriesAreInvisibleToOtherTenants()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var shared = new InMemoryMemoryStore();
        var tenantA = new TenantScopedMemoryStore(shared, "tenant-a");
        var tenantB = new TenantScopedMemoryStore(shared, "tenant-b");

        await tenantA.SetAsync(new MemoryEntry("secret", "notes", "Tenant A secret.", null, null), ct);

        Assert.That(await tenantA.GetAsync("notes", "secret", ct), Is.Not.Null, "Tenant A cannot read its own entry.");
        Assert.That(await tenantB.GetAsync("notes", "secret", ct), Is.Null, "Tenant B read tenant A's entry.");

        var found = await tenantB.SearchAsync("notes", "secret", 5, ct);
        Assert.That(found.Select(r => r.Key), Does.Not.Contain("secret"), "Tenant B's search returned tenant A's entry.");
    }

    [Test]
    public async Task TenantRuns_AreInvisibleAndUnclaimableAcrossTenants()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = new InMemoryAgentRunBackend(TimeProvider.System);
        var tenantA = new TenantScopedRunBackend(inner, "tenant-a");
        var tenantB = new TenantScopedRunBackend(inner, "tenant-b");

        var submission = await tenantA.SubmitAsync(new AgentRunRequest("chat", "{}"), ct);

        Assert.That(await tenantA.GetAsync(submission.RunId, ct), Is.Not.Null, "Tenant A cannot read its own run.");
        Assert.That(await tenantB.GetAsync(submission.RunId, ct), Is.Null, "Tenant B read tenant A's run.");
        Assert.That(await tenantB.ClaimAsync("worker-b", TimeSpan.FromSeconds(30), ct), Is.Null,
            "Tenant B claimed tenant A's queued run.");

        var crossTenantSubmit = new AgentRunRequest("chat", "{}") with { ScopeKey = "tenant-a" };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            tenantB.SubmitAsync(crossTenantSubmit, ct).AsTask());

        Assert.That(await tenantA.ClaimAsync("worker-a", TimeSpan.FromSeconds(30), ct), Is.Not.Null,
            "Tenant A could not claim its own run.");
    }

    /// <summary>Sends six user turns, passing the growing history on each call, as a caller of the session would.</summary>
    private static async Task RunSixTurnsAsync(IAgentSession session, CancellationToken ct)
    {
        var history = new List<AgentMessage>();
        for (var turn = 1; turn <= 6; turn++)
        {
            history.Add(new AgentMessage("user", $"message {turn}", null, null, null, null));
            var result = await session.InvokeAsync(history, ct);
            history.AddRange(result.Output);
        }
    }

    [Test]
    public async Task ContextWindow_LimitsTheHistoryTheModelReceives()
    {
        var ct = TestContext.CurrentContext.CancellationToken;

        // Control: the same six-turn conversation with no window.
        var control = new ScriptedChatClient(_ => "ok");
        var controlSession = AgentTestKit.CreateSession(control, "ctx-control", []);
        await RunSixTurnsAsync(controlSession, ct);

        // Guarded: the window keeps only the most recent four messages.
        var guarded = new ScriptedChatClient(_ => "ok");
        var guardedSession = AgentTestKit.CreateSession(
            guarded,
            "ctx-window",
            [new ContextWindowFeature(maxMessages: 4)]);
        await RunSixTurnsAsync(guardedSession, ct);

        TestContext.Out.WriteLine($"Control message counts per call: {string.Join(", ", control.MessageCounts)}");
        TestContext.Out.WriteLine($"Windowed message counts per call: {string.Join(", ", guarded.MessageCounts)}");

        Assert.That(control.MessageCounts.Last(), Is.GreaterThan(4),
            "The control conversation did not grow, so the window is not being tested.");
        Assert.That(guarded.MessageCounts.Last(), Is.LessThan(control.MessageCounts.Last()),
            "The window did not reduce the history sent to the model.");
        Assert.That(guarded.MessageCounts.Max(), Is.LessThanOrEqualTo(4),
            "The model received more messages than the window allows.");
    }
}
