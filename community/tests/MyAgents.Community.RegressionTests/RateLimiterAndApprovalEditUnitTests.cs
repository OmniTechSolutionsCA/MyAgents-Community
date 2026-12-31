using System.Text.Json;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Chat;

namespace MyAgents.Tests;

/// <summary>
/// <see cref="TokenBucketModelRateLimiter"/> (per-model concurrency and requests-per-minute caps) and
/// <see cref="ToolApprovalDecision.ApproveWithEdits"/> (a reviewer changes a tool call's arguments before it runs).
/// </summary>
/// <remarks>
/// The chat runtime does not consult <see cref="IModelRateLimiter"/> (only the Postgres and Aspire packages register
/// one), so the limiter is tested directly.
/// </remarks>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class RateLimiterAndApprovalEditUnitTests
{
    private static readonly TimeSpan Blocked = TimeSpan.FromMilliseconds(300);

    /// <summary>True when <paramref name="pending"/> is still waiting after <see cref="Blocked"/>.</summary>
    private static async Task<bool> StillWaiting(Task pending) =>
        await Task.WhenAny(pending, Task.Delay(Blocked)) != pending;

    // ---------------------------------------------------------------- Concurrency

    [Test]
    public async Task Concurrency_ASecondCallerWaitsUntilTheFirstReleases()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var limiter = new TokenBucketModelRateLimiter(maxConcurrentPerModel: 1, requestsPerMinute: 100);

        var first = await limiter.AcquireAsync("model-a", cancellationToken: ct);
        var second = limiter.AcquireAsync("model-a", cancellationToken: ct).AsTask();

        Assert.That(await StillWaiting(second), Is.True, "The second caller must wait for the slot.");
        await first.DisposeAsync();
        await using var handle = await second.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.That(second.IsCompletedSuccessfully, Is.True);
    }

    [Test]
    public async Task Concurrency_CallersUpToTheCapRunTogether()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var limiter = new TokenBucketModelRateLimiter(maxConcurrentPerModel: 3, requestsPerMinute: 100);

        var handles = new List<IAsyncDisposable>();
        for (var i = 0; i < 3; i++)
            handles.Add(await limiter.AcquireAsync("model-a", cancellationToken: ct).AsTask().WaitAsync(TimeSpan.FromSeconds(2), ct));

        Assert.That(handles, Has.Count.EqualTo(3));
        foreach (var h in handles)
            await h.DisposeAsync();
    }

    [Test]
    public async Task Models_HaveIndependentBuckets()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var limiter = new TokenBucketModelRateLimiter(maxConcurrentPerModel: 1, requestsPerMinute: 100);

        await using var a = await limiter.AcquireAsync("model-a", cancellationToken: ct);
        var b = limiter.AcquireAsync("model-b", cancellationToken: ct).AsTask();

        Assert.That(await StillWaiting(b), Is.False, "A different model must not wait on model-a's slot.");
        await (await b).DisposeAsync();
    }

    [Test]
    public async Task ModelIds_AreCaseInsensitive_AndShareABucket()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var limiter = new TokenBucketModelRateLimiter(maxConcurrentPerModel: 1, requestsPerMinute: 100);

        var first = await limiter.AcquireAsync("Model-A", cancellationToken: ct);
        var second = limiter.AcquireAsync("model-a", cancellationToken: ct).AsTask();

        Assert.That(await StillWaiting(second), Is.True);
        await first.DisposeAsync();
        await (await second.WaitAsync(TimeSpan.FromSeconds(5), ct)).DisposeAsync();
    }

    [Test]
    public async Task DisposingAHandleTwice_ReleasesOnlyOneSlot()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var limiter = new TokenBucketModelRateLimiter(maxConcurrentPerModel: 1, requestsPerMinute: 100);

        var first = await limiter.AcquireAsync("model-a", cancellationToken: ct);
        await first.DisposeAsync();
        await first.DisposeAsync();

        await using var second = await limiter.AcquireAsync("model-a", cancellationToken: ct);
        var third = limiter.AcquireAsync("model-a", cancellationToken: ct).AsTask();

        Assert.That(await StillWaiting(third), Is.True, "A double dispose must not create an extra slot.");
        await second.DisposeAsync();
        await (await third.WaitAsync(TimeSpan.FromSeconds(5), ct)).DisposeAsync();
    }

    [Test]
    public async Task ACancelledWaiter_DoesNotLeakASlot()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var limiter = new TokenBucketModelRateLimiter(maxConcurrentPerModel: 1, requestsPerMinute: 100);

        var holder = await limiter.AcquireAsync("model-a", cancellationToken: ct);
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
        {
            await Assert.CatchAsync<OperationCanceledException>(async () => await limiter.AcquireAsync("model-a", cancellationToken: cts.Token));
        }

        await holder.DisposeAsync();
        var next = limiter.AcquireAsync("model-a", cancellationToken: ct).AsTask();
        Assert.That(await StillWaiting(next), Is.False, "The slot must be free once its holder releases it.");
        await (await next).DisposeAsync();
    }

    // ---------------------------------------------------------------- Requests per minute

    [Test]
    public async Task RequestsPerMinute_TheCallOverTheCapWaits_EvenWithAFreeConcurrencySlot()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var limiter = new TokenBucketModelRateLimiter(maxConcurrentPerModel: 10, requestsPerMinute: 2);

        await (await limiter.AcquireAsync("model-a", cancellationToken: ct)).DisposeAsync();
        await (await limiter.AcquireAsync("model-a", cancellationToken: ct)).DisposeAsync();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var third = limiter.AcquireAsync("model-a", cancellationToken: cts.Token).AsTask();
        Assert.That(await StillWaiting(third), Is.True, "The third request inside one minute must wait.");

        cts.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await third);
    }

    // ---------------------------------------------------------------- Argument validation

    [Test]
    public void Limiter_RejectsNonPositiveCaps()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = new TokenBucketModelRateLimiter(maxConcurrentPerModel: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = new TokenBucketModelRateLimiter(requestsPerMinute: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = new TokenBucketModelRateLimiter(maxConcurrentPerModel: -1));
        });
    }

    [TestCase("")]
    [TestCase("   ")]
    public async Task Limiter_RejectsABlankModelId(string modelId)
    {
        using var limiter = new TokenBucketModelRateLimiter();
        await Assert.CatchAsync<ArgumentException>(async () => await limiter.AcquireAsync(modelId));
    }

    [Test]
    public async Task Limiter_RejectsANullModelId()
    {
        using var limiter = new TokenBucketModelRateLimiter();
        await Assert.CatchAsync<ArgumentException>(async () => await limiter.AcquireAsync(null!));
    }

    // ---------------------------------------------------------------- ApproveWithEdits

    private static IAgentSession DeleteFileAgent(ScriptedTool tool, IToolApprovalPolicy policy, out ScriptedToolCallClient model)
    {
        model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer(
            "delete_file",
            1,
            "done",
            _ => new Dictionary<string, object?> { ["name"] = "important.txt" }));
        return ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions(),
            [new ToolsFeature(tool), new ServiceFeature<IToolApprovalPolicy>(policy)]);
    }

    [Test]
    public async Task ApproveWithEdits_TheToolRunsWithTheReviewersArguments()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Returning("delete_file", "deleted");
        var policy = new RuleBasedToolApprovalPolicy().AddRule(request => request.ToolName == "delete_file"
            ? ToolApprovalDecision.ApproveWithEdits("""{"name":"scratch.txt"}""", decidedBy: "reviewer")
            : null);
        var session = DeleteFileAgent(tool, policy, out _);

        await session.InvokeAsync(AgentTestKit.UserMessage("Delete it."), ct);

        Assert.That(tool.Arguments, Has.Count.EqualTo(1));
        using var args = JsonDocument.Parse(tool.Arguments[0]);
        Assert.That(args.RootElement.GetProperty("name").GetString(), Is.EqualTo("scratch.txt"));
    }

    [Test]
    public async Task PlainApproval_TheToolRunsWithTheModelsArguments()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Returning("delete_file", "deleted");
        var policy = new RuleBasedToolApprovalPolicy().AddRule(_ => ToolApprovalDecision.Approve("reviewer"));
        var session = DeleteFileAgent(tool, policy, out _);

        await session.InvokeAsync(AgentTestKit.UserMessage("Delete it."), ct);

        using var args = JsonDocument.Parse(tool.Arguments.Single());
        Assert.That(args.RootElement.GetProperty("name").GetString(), Is.EqualTo("important.txt"));
    }

    [Test]
    public async Task Rejection_TheToolNeverRuns()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Returning("delete_file", "deleted");
        var policy = new RuleBasedToolApprovalPolicy().AddRule(_ => ToolApprovalDecision.Reject("reviewer", "no"));
        var session = DeleteFileAgent(tool, policy, out _);

        try
        {
            await session.InvokeAsync(AgentTestKit.UserMessage("Delete it."), ct);
        }
        catch (Exception ex)
        {
            TestContext.Out.WriteLine($"Turn ended with: {ex.GetType().Name}: {ex.Message}");
        }

        Assert.That(tool.Calls, Is.Zero);
    }

    [Test]
    public void ApproveWithEdits_CarriesTheEditAndIsAnApproval()
    {
        var decision = ToolApprovalDecision.ApproveWithEdits("""{"name":"x"}""", "reviewer", "trimmed", ApprovalScope.Once);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Status, Is.EqualTo(ToolApprovalStatus.Approved));
            Assert.That(decision.ModifiedArgumentsJson, Is.EqualTo("""{"name":"x"}"""));
            Assert.That(decision.DecidedBy, Is.EqualTo("reviewer"));
            Assert.That(decision.Reason, Is.EqualTo("trimmed"));
            Assert.That(ToolApprovalDecision.Approve().ModifiedArgumentsJson, Is.Null);
        });
    }

    [TestCase("")]
    [TestCase("  ")]
    public void ApproveWithEdits_RejectsBlankArguments(string json) =>
        Assert.Throws<ArgumentException>(() => ToolApprovalDecision.ApproveWithEdits(json));

    [Test]
    public void ApproveWithEdits_RejectsMalformedJson() =>
        Assert.That(() => ToolApprovalDecision.ApproveWithEdits("{not json"), Throws.InstanceOf<JsonException>());
}
