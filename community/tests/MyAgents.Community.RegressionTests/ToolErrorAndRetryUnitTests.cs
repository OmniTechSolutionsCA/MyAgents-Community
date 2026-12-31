using System.Text.Json;
using Microsoft.Extensions.AI;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;

namespace MyAgents.Tests;

/// <summary>
/// How a failing tool is surfaced (<see cref="ToolErrorMode"/>, unknown tools, the consecutive-error budget) and how it
/// is retried (<see cref="ToolRetryPolicy"/>, <see cref="ToolPolicyRegistry"/>, <see cref="ResilientTool"/>).
/// The model is scripted; every tool is a real <see cref="ITool"/> run by the real runtime.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class ToolErrorAndRetryUnitTests
{
    private static JsonElement LastToolResult(ScriptedToolCallClient model)
    {
        var text = ScriptedToolCallClient.ToolResultTexts(model.Requests[^1]).Last();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    // ---------------------------------------------------------------- ToolErrorMode

    [Test]
    public async Task ReturnToModel_AFailingTool_BecomesAnErrorPayload_AndTheTurnCompletes()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Failing("lookup", () => new InvalidOperationException("disk unavailable"));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 1, "recovered"));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions { ToolErrorMode = ToolErrorMode.ReturnToModel },
            [new ToolsFeature(tool)]);

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("Look it up."), ct);

        var payload = LastToolResult(model);
        Assert.Multiple(() =>
        {
            Assert.That(AgentTestKit.AssistantText(result), Does.Contain("recovered"));
            Assert.That(payload.GetProperty("error").GetBoolean(), Is.True);
            Assert.That(payload.GetProperty("tool").GetString(), Is.EqualTo("lookup"));
            Assert.That(payload.GetProperty("type").GetString(), Is.EqualTo(nameof(InvalidOperationException)));
            Assert.That(payload.GetProperty("message").GetString(), Is.EqualTo("disk unavailable"));
            Assert.That(payload.GetProperty("retryable").GetBoolean(), Is.False);
            Assert.That(payload.TryGetProperty("details", out _), Is.False, "Details must be absent unless requested.");
        });
    }

    [Test]
    public async Task Throw_IsTheDefault_SoAFailingToolAbortsTheTurn()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Failing("lookup", () => new InvalidOperationException("disk unavailable"));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 1));
        var session = ToolPolicyKit.Session(model, new ChatClientRuntimeOptions(), [new ToolsFeature(tool)]);

        var thrown = await Assert.CatchAsync(async () => await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct));

        Assert.That(ToolPolicyKit.FindInChain<InvalidOperationException>(thrown)?.Message, Is.EqualTo("disk unavailable"));
        Assert.That(model.Calls, Is.EqualTo(1), "The model must not be asked again after the tool threw.");
    }

    [Test]
    public async Task IncludeToolErrorDetails_AddsTheExceptionDetailsToThePayload()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Failing("lookup", () => new InvalidOperationException("disk unavailable"));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 1));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions { ToolErrorMode = ToolErrorMode.ReturnToModel, IncludeToolErrorDetails = true },
            [new ToolsFeature(tool)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.That(LastToolResult(model).GetProperty("details").GetString(), Does.Contain("disk unavailable"));
    }

    [Test]
    public async Task ARetryableToolFailure_IsReportedAsRetryable()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Failing("lookup", () => new ToolFailureException("busy", retryable: true));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 1));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions { ToolErrorMode = ToolErrorMode.ReturnToModel },
            [new ToolsFeature(tool)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.That(LastToolResult(model).GetProperty("retryable").GetBoolean(), Is.True);
    }

    // ---------------------------------------------------------------- MaxConsecutiveToolErrors

    [Test]
    public async Task ConsecutiveErrorBudget_AbortsTheTurnOnTheFailureThatReachesIt()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Failing("lookup", () => new InvalidOperationException("still broken"));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 10));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions
            {
                ToolErrorMode = ToolErrorMode.ReturnToModel,
                MaxConsecutiveToolErrors = 3,
                MaxToolRoundTrips = 20,
            },
            [new ToolsFeature(tool)]);

        var thrown = await Assert.CatchAsync(async () => await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct));

        var budget = ToolPolicyKit.FindInChain<ToolErrorBudgetExceededException>(thrown);
        Assert.That(budget, Is.Not.Null, $"Expected the error budget to abort the turn, got: {thrown}");
        Assert.Multiple(() =>
        {
            Assert.That(budget!.ToolName, Is.EqualTo("lookup"));
            Assert.That(budget.MaxConsecutiveErrors, Is.EqualTo(3));
            Assert.That(tool.Calls, Is.EqualTo(3));
        });
    }

    [Test]
    public async Task ConsecutiveErrorBudget_OfZero_IsDisabled()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Failing("lookup", () => new InvalidOperationException("still broken"));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 5, "gave up"));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions
            {
                ToolErrorMode = ToolErrorMode.ReturnToModel,
                MaxConsecutiveToolErrors = 0,
                MaxToolRoundTrips = 10,
            },
            [new ToolsFeature(tool)]);

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.Multiple(() =>
        {
            Assert.That(AgentTestKit.AssistantText(result), Does.Contain("gave up"));
            Assert.That(tool.Calls, Is.EqualTo(5));
        });
    }

    [Test]
    public async Task ConsecutiveErrorBudget_IsResetByASuccessfulCall()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        // Fail, fail, succeed, fail, fail: never three failures in a row.
        var tool = new ScriptedTool("lookup", (attempt, _, _) => attempt == 3
            ? Task.FromResult("ok")
            : Task.FromException<string>(new InvalidOperationException("flaky")));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 5, "finished"));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions
            {
                ToolErrorMode = ToolErrorMode.ReturnToModel,
                MaxConsecutiveToolErrors = 3,
                MaxToolRoundTrips = 10,
            },
            [new ToolsFeature(tool)]);

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.Multiple(() =>
        {
            Assert.That(AgentTestKit.AssistantText(result), Does.Contain("finished"));
            Assert.That(tool.Calls, Is.EqualTo(5));
        });
    }

    // ---------------------------------------------------------------- Unknown tools

    [Test]
    public async Task UnknownTool_ReturnsACorrectivePayloadListingTheAvailableTools()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var known = ScriptedTool.Returning("get_weather", "sunny");
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("get_wether", 1, "corrected"));
        var session = ToolPolicyKit.Session(model, new ChatClientRuntimeOptions(), [new ToolsFeature(known)]);

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("Weather?"), ct);

        var payload = LastToolResult(model);
        Assert.Multiple(() =>
        {
            Assert.That(AgentTestKit.AssistantText(result), Does.Contain("corrected"));
            Assert.That(payload.GetProperty("type").GetString(), Is.EqualTo("UnknownTool"));
            Assert.That(payload.GetProperty("tool").GetString(), Is.EqualTo("get_wether"));
            Assert.That(payload.GetProperty("retryable").GetBoolean(), Is.True);
            Assert.That(
                payload.GetProperty("availableTools").EnumerateArray().Select(e => e.GetString()),
                Is.EquivalentTo(new[] { "get_weather" }));
            Assert.That(known.Calls, Is.Zero);
        });
    }

    [Test]
    public async Task TerminateOnUnknownTool_AbortsTheTurn()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var known = ScriptedTool.Returning("get_weather", "sunny");
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("get_wether", 1));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions { TerminateOnUnknownTool = true },
            [new ToolsFeature(known)]);

        var thrown = await Assert.CatchAsync(async () => await session.InvokeAsync(AgentTestKit.UserMessage("Weather?"), ct));

        Assert.That(ToolPolicyKit.FindInChain<InvalidOperationException>(thrown)?.Message, Does.Contain("get_wether"));
    }

    // ---------------------------------------------------------------- Per-tool error policy

    [Test]
    public async Task ToolPolicyRegistry_ErrorPolicy_OverridesTheRuntimeDefaultForThatToolOnly()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Failing("lookup", () => new InvalidOperationException("broken"));
        var registry = new ToolPolicyRegistry().SetError("lookup", new ToolErrorPolicy(ToolErrorMode.ReturnToModel));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 1, "handled"));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions { ToolErrorMode = ToolErrorMode.Throw },
            [new ToolsFeature(tool), new ServiceFeature<ToolPolicyRegistry>(registry)]);

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.That(AgentTestKit.AssistantText(result), Does.Contain("handled"));
        Assert.That(LastToolResult(model).GetProperty("error").GetBoolean(), Is.True);
    }

    // ---------------------------------------------------------------- ToolRetryPolicy through the runtime

    [Test]
    public async Task DefaultRetryPolicy_RetriesATransientFailureUntilItSucceeds()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = new ScriptedTool("lookup", (attempt, _, _) => attempt < 3
            ? Task.FromException<string>(new IOException("transient"))
            : Task.FromResult("value-42"));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 1));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions { DefaultToolRetryPolicy = new ToolRetryPolicy { MaxAttempts = 3 } },
            [new ToolsFeature(tool)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.Multiple(() =>
        {
            Assert.That(tool.Calls, Is.EqualTo(3));
            Assert.That(ScriptedToolCallClient.ToolResultTexts(model.Requests[^1]).Last(), Is.EqualTo("value-42"));
        });
    }

    [Test]
    public async Task WithoutARetryPolicy_ATransientFailureIsNotRetried()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Failing("lookup", () => new IOException("transient"));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 1));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions { ToolErrorMode = ToolErrorMode.ReturnToModel },
            [new ToolsFeature(tool)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.That(tool.Calls, Is.EqualTo(1));
    }

    [Test]
    public async Task RetryPolicy_StopsAtMaxAttempts_AndReportsTheLastFailure()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = new ScriptedTool("lookup", (attempt, _, _) =>
            Task.FromException<string>(new IOException($"attempt {attempt} failed")));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 1));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions
            {
                ToolErrorMode = ToolErrorMode.ReturnToModel,
                DefaultToolRetryPolicy = new ToolRetryPolicy { MaxAttempts = 2 },
            },
            [new ToolsFeature(tool)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.Multiple(() =>
        {
            Assert.That(tool.Calls, Is.EqualTo(2));
            Assert.That(LastToolResult(model).GetProperty("message").GetString(), Is.EqualTo("attempt 2 failed"));
        });
    }

    [Test]
    public async Task RetryPolicy_DoesNotRetryANonRetryableToolFailure()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Failing("lookup", () => new ToolFailureException("bad input", retryable: false));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 1));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions
            {
                ToolErrorMode = ToolErrorMode.ReturnToModel,
                DefaultToolRetryPolicy = new ToolRetryPolicy { MaxAttempts = 3 },
            },
            [new ToolsFeature(tool)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.That(tool.Calls, Is.EqualTo(1));
    }

    [Test]
    public async Task RetryPolicy_ShouldRetryPredicate_CanVetoARetry()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Failing("lookup", () => new IOException("transient"));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 1));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions
            {
                ToolErrorMode = ToolErrorMode.ReturnToModel,
                DefaultToolRetryPolicy = new ToolRetryPolicy { MaxAttempts = 3, ShouldRetry = _ => false },
            },
            [new ToolsFeature(tool)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.That(tool.Calls, Is.EqualTo(1));
    }

    [Test]
    public async Task RetryPolicy_Timeout_StopsASlowToolAndReportsATimeout()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = new ScriptedTool("slow", async (_, _, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return "too late";
        });
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("slow", 1));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions
            {
                ToolErrorMode = ToolErrorMode.ReturnToModel,
                DefaultToolRetryPolicy = new ToolRetryPolicy { Timeout = TimeSpan.FromMilliseconds(200) },
            },
            [new ToolsFeature(tool)]);

        var started = DateTime.UtcNow;
        await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.Multiple(() =>
        {
            Assert.That(LastToolResult(model).GetProperty("type").GetString(), Is.EqualTo(nameof(TimeoutException)));
            Assert.That(DateTime.UtcNow - started, Is.LessThan(TimeSpan.FromSeconds(10)));
        });
    }

    [Test]
    public async Task ToolPolicyRegistry_RetryPolicy_AppliesToItsToolOnly()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var retried = new ScriptedTool("retried", (attempt, _, _) => attempt < 2
            ? Task.FromException<string>(new IOException("transient"))
            : Task.FromResult("ok"));
        var plain = ScriptedTool.Failing("plain", () => new IOException("transient"));
        var registry = new ToolPolicyRegistry().SetRetry("retried", new ToolRetryPolicy { MaxAttempts = 2 });
        var model = new ScriptedToolCallClient(messages =>
        {
            var results = ScriptedToolCallClient.ToolResultTexts(messages).Count;
            return results switch
            {
                0 => ScriptedToolCallClient.ToolCall("c1", "retried", new Dictionary<string, object?>()),
                1 => ScriptedToolCallClient.ToolCall("c2", "plain", new Dictionary<string, object?>()),
                _ => ScriptedToolCallClient.Text("done"),
            };
        });
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions { ToolErrorMode = ToolErrorMode.ReturnToModel },
            [new ToolsFeature(retried, plain), new ServiceFeature<ToolPolicyRegistry>(registry)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.Multiple(() =>
        {
            Assert.That(retried.Calls, Is.EqualTo(2));
            Assert.That(plain.Calls, Is.EqualTo(1));
        });
    }

    // ---------------------------------------------------------------- ToolRetryPolicy validation

    private static IEnumerable<TestCaseData> InvalidRetryPolicies()
    {
        yield return new TestCaseData(new ToolRetryPolicy { MaxAttempts = 0 }).SetName("RetryPolicy_ZeroAttempts_IsRejected");
        yield return new TestCaseData(new ToolRetryPolicy { Timeout = TimeSpan.Zero }).SetName("RetryPolicy_ZeroTimeout_IsRejected");
        yield return new TestCaseData(new ToolRetryPolicy { InitialDelay = TimeSpan.FromSeconds(-1) }).SetName("RetryPolicy_NegativeDelay_IsRejected");
        yield return new TestCaseData(new ToolRetryPolicy { BackoffMultiplier = 0.5 }).SetName("RetryPolicy_ShrinkingBackoff_IsRejected");
        yield return new TestCaseData(new ToolRetryPolicy { MaxDelay = TimeSpan.FromSeconds(-1) }).SetName("RetryPolicy_NegativeMaxDelay_IsRejected");
        yield return new TestCaseData(new ToolRetryPolicy { JitterFactor = 1.5 }).SetName("RetryPolicy_JitterAboveOne_IsRejected");
        yield return new TestCaseData(new ToolRetryPolicy { JitterFactor = -0.1 }).SetName("RetryPolicy_NegativeJitter_IsRejected");
    }

    [TestCaseSource(nameof(InvalidRetryPolicies))]
    public void InvalidRetryPolicy_FailsValidation(ToolRetryPolicy policy) =>
        Assert.Throws<ArgumentOutOfRangeException>(policy.Validate);

    [Test]
    public void RetryPolicy_BoundaryValues_PassValidation()
    {
        var policy = new ToolRetryPolicy
        {
            MaxAttempts = 1,
            Timeout = TimeSpan.FromTicks(1),
            InitialDelay = TimeSpan.Zero,
            BackoffMultiplier = 1.0,
            MaxDelay = TimeSpan.Zero,
            JitterFactor = 1.0,
        };

        Assert.DoesNotThrow(policy.Validate);
    }

    [Test]
    public void DefaultShouldRetry_RetriesOrdinaryErrors_ButNotCancellationOrNonRetryableFailures()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ToolRetryExecutor.DefaultShouldRetry(new IOException()), Is.True);
            Assert.That(ToolRetryExecutor.DefaultShouldRetry(new ToolFailureException("x", retryable: true)), Is.True);
            Assert.That(ToolRetryExecutor.DefaultShouldRetry(new ToolFailureException("x", retryable: false)), Is.False);
            Assert.That(ToolRetryExecutor.DefaultShouldRetry(new OperationCanceledException()), Is.False);
            Assert.That(ToolRetryExecutor.DefaultShouldRetry(new TaskCanceledException()), Is.False);
        });
    }

    // ---------------------------------------------------------------- ResilientTool

    [Test]
    public async Task ResilientTool_RetriesUntilSuccess_AndKeepsTheInnerToolsIdentity()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = new ScriptedTool("lookup", (attempt, _, _) => attempt < 3
            ? Task.FromException<string>(new IOException("transient"))
            : Task.FromResult("ok"), "Looks things up.");
        var resilient = new ResilientTool(inner, maxAttempts: 3);

        var result = await resilient.InvokeAsync("{}", ct);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo("ok"));
            Assert.That(inner.Calls, Is.EqualTo(3));
            Assert.That(resilient.Name, Is.EqualTo(inner.Name));
            Assert.That(resilient.Description, Is.EqualTo(inner.Description));
            Assert.That(resilient.ParametersSchemaJson, Is.EqualTo(inner.ParametersSchemaJson));
        });
    }

    [Test]
    public async Task ResilientTool_GivesUpAfterMaxAttempts()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = ScriptedTool.Failing("lookup", () => new IOException("transient"));
        var resilient = new ResilientTool(inner, maxAttempts: 2);

        await Assert.ThrowsAsync<IOException>(async () => await resilient.InvokeAsync("{}", ct));
        Assert.That(inner.Calls, Is.EqualTo(2));
    }

    [Test]
    public async Task ResilientTool_Timeout_ThrowsTimeoutException()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = new ScriptedTool("slow", async (_, _, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return "too late";
        });
        var resilient = new ResilientTool(inner, timeout: TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAsync<TimeoutException>(async () => await resilient.InvokeAsync("{}", ct));
    }

    [Test]
    public async Task ResilientTool_CallerCancellation_IsPropagated_AndNeverRetried()
    {
        using var cts = new CancellationTokenSource();
        var inner = new ScriptedTool("slow", async (_, _, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return "too late";
        });
        var resilient = new ResilientTool(inner, maxAttempts: 5);
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.CatchAsync<OperationCanceledException>(async () => await resilient.InvokeAsync("{}", cts.Token));
        Assert.That(inner.Calls, Is.EqualTo(1));
    }

    [Test]
    public async Task ResilientTool_InvokeContent_WrapsATextResultAsOneTextPart()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var resilient = new ResilientTool(ScriptedTool.Returning("lookup", "plain text"));

        var parts = await resilient.InvokeContentAsync("{}", ct);

        Assert.That(parts, Has.Count.EqualTo(1));
        Assert.That(parts[0], Is.InstanceOf<TextAgentContent>());
        Assert.That(((TextAgentContent)parts[0]).Text, Is.EqualTo("plain text"));
    }

    [Test]
    public void ResilientTool_RejectsInvalidConstructorArguments()
    {
        var inner = ScriptedTool.Returning("lookup", "ok");
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentNullException>(() => _ = new ResilientTool(null!));
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = new ResilientTool(inner, maxAttempts: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = new ResilientTool(inner, timeout: TimeSpan.Zero));
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = new ResilientTool(inner, retryDelay: TimeSpan.FromSeconds(-1)));
        });
    }

    [Test]
    public async Task ResilientTool_InTheRuntime_ATransientFailureIsInvisibleToTheModel()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var inner = new ScriptedTool("lookup", (attempt, _, _) => attempt < 2
            ? Task.FromException<string>(new IOException("transient"))
            : Task.FromResult("value-7"));
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("lookup", 1));
        var session = ToolPolicyKit.Session(
            model,
            new ChatClientRuntimeOptions(),
            [new ToolsFeature(new ResilientTool(inner, maxAttempts: 2))]);

        await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.That(ScriptedToolCallClient.ToolResultTexts(model.Requests[^1]).Last(), Does.Contain("value-7"));
    }
}
