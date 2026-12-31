using System.Text.Json;
using Microsoft.Extensions.AI;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;

namespace MyAgents.Tests;

/// <summary>
/// <see cref="ToolLoopPolicy"/> (per-tool and identical-call limits with Error, End and Continue exits) and
/// <see cref="AgentToolChoice"/> (what tool mode the runtime asks the provider for, and which setting wins).
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class ToolLoopAndChoiceUnitTests
{
    private static ChatClientRuntimeOptions LoopOptions(ToolLoopPolicy policy) => new()
    {
        DefaultToolLoopPolicy = policy,
        MaxToolRoundTrips = 20,
    };

    // ---------------------------------------------------------------- MaxCallsPerTool

    [Test]
    public async Task MaxCallsPerTool_Error_AbortsTheTurnBeforeTheExtraCallRuns()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Returning("search", "result");
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("search", 10, arguments: i => new Dictionary<string, object?> { ["name"] = $"q{i}" }));
        var session = ToolPolicyKit.Session(
            model,
            LoopOptions(new ToolLoopPolicy { MaxCallsPerTool = 2, ExitBehavior = ToolLoopExitBehavior.Error }),
            [new ToolsFeature(tool)]);

        var thrown = await Assert.CatchAsync(async () => await session.InvokeAsync(AgentTestKit.UserMessage("Search."), ct));

        var limit = ToolPolicyKit.FindInChain<ToolLoopLimitExceededException>(thrown);
        Assert.That(limit, Is.Not.Null, $"Expected a loop-limit error, got: {thrown}");
        Assert.Multiple(() =>
        {
            Assert.That(limit!.ToolName, Is.EqualTo("search"));
            Assert.That(tool.Calls, Is.EqualTo(2), "The call over the limit must not run.");
        });
    }

    [Test]
    public void ErrorIsTheDefaultExitBehavior()
    {
        Assert.That(new ToolLoopPolicy().ExitBehavior, Is.EqualTo(ToolLoopExitBehavior.Error));
    }

    [Test]
    public async Task MaxCallsPerTool_End_TellsTheModelToStop_AndDisablesTools()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Returning("search", "result");
        var model = new OptionsRecordingClient(messages =>
        {
            var results = ScriptedToolCallClient.ToolResultTexts(messages);
            return results.Any(r => r.Contains("ToolLoopLimit", StringComparison.Ordinal))
                ? ScriptedToolCallClient.Text("final answer")
                : ScriptedToolCallClient.ToolCall($"c{results.Count}", "search", new Dictionary<string, object?> { ["name"] = $"q{results.Count}" });
        });
        var session = ToolPolicyKit.Session(
            model,
            LoopOptions(new ToolLoopPolicy { MaxCallsPerTool = 2, ExitBehavior = ToolLoopExitBehavior.End }),
            [new ToolsFeature(tool)]);

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("Search."), ct);

        var limitPayload = ScriptedToolCallClient.ToolResultTexts(model.Requests[^1]).Last();
        using var doc = JsonDocument.Parse(limitPayload);
        Assert.Multiple(() =>
        {
            Assert.That(AgentTestKit.AssistantText(result), Does.Contain("final answer"));
            Assert.That(tool.Calls, Is.EqualTo(2));
            Assert.That(doc.RootElement.GetProperty("type").GetString(), Is.EqualTo("ToolLoopLimit"));
            Assert.That(doc.RootElement.GetProperty("retryable").GetBoolean(), Is.False);
            Assert.That(model.ToolModes[^1], Is.EqualTo(ChatToolMode.None), "Tools must be disabled after the limit.");
        });
    }

    [Test]
    public async Task MaxCallsPerTool_Continue_IsAdvisory_AndEveryCallRuns()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Returning("search", "result");
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("search", 4, "done", i => new Dictionary<string, object?> { ["name"] = $"q{i}" }));
        var session = ToolPolicyKit.Session(
            model,
            LoopOptions(new ToolLoopPolicy { MaxCallsPerTool = 2, ExitBehavior = ToolLoopExitBehavior.Continue }),
            [new ToolsFeature(tool)]);

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("Search."), ct);

        Assert.That(AgentTestKit.AssistantText(result), Does.Contain("done"));
        Assert.That(tool.Calls, Is.EqualTo(4));
    }

    [Test]
    public async Task MaxCallsPerTool_ExactlyAtTheLimit_IsAllowed()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Returning("search", "result");
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("search", 2, "done", i => new Dictionary<string, object?> { ["name"] = $"q{i}" }));
        var session = ToolPolicyKit.Session(
            model,
            LoopOptions(new ToolLoopPolicy { MaxCallsPerTool = 2 }),
            [new ToolsFeature(tool)]);

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("Search."), ct);

        Assert.That(AgentTestKit.AssistantText(result), Does.Contain("done"));
        Assert.That(tool.Calls, Is.EqualTo(2));
    }

    [Test]
    public async Task MaxCallsPerTool_CountsEachToolSeparately()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var a = ScriptedTool.Returning("a", "ra");
        var b = ScriptedTool.Returning("b", "rb");
        // a, b, a, b: each tool is called twice, which is within a per-tool limit of two.
        var model = new ScriptedToolCallClient(messages =>
        {
            var n = ScriptedToolCallClient.ToolResultTexts(messages).Count;
            return n < 4
                ? ScriptedToolCallClient.ToolCall($"c{n}", n % 2 == 0 ? "a" : "b", new Dictionary<string, object?> { ["name"] = $"q{n}" })
                : ScriptedToolCallClient.Text("done");
        });
        var session = ToolPolicyKit.Session(model, LoopOptions(new ToolLoopPolicy { MaxCallsPerTool = 2 }), [new ToolsFeature(a, b)]);

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.That(AgentTestKit.AssistantText(result), Does.Contain("done"));
        Assert.That((a.Calls, b.Calls), Is.EqualTo((2, 2)));
    }

    // ---------------------------------------------------------------- MaxIdenticalToolCalls

    [Test]
    public async Task MaxIdenticalToolCalls_RejectsTheSameCallRepeated()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Returning("search", "result");
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("search", 10));
        var session = ToolPolicyKit.Session(model, LoopOptions(new ToolLoopPolicy { MaxIdenticalToolCalls = 2 }), [new ToolsFeature(tool)]);

        var thrown = await Assert.CatchAsync(async () => await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct));

        Assert.That(ToolPolicyKit.FindInChain<ToolLoopLimitExceededException>(thrown), Is.Not.Null, $"Got: {thrown}");
        Assert.That(tool.Calls, Is.EqualTo(2));
    }

    [Test]
    public async Task MaxIdenticalToolCalls_AllowsTheSameToolWithDifferentArguments()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Returning("search", "result");
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("search", 5, "done", i => new Dictionary<string, object?> { ["name"] = $"q{i}" }));
        var session = ToolPolicyKit.Session(model, LoopOptions(new ToolLoopPolicy { MaxIdenticalToolCalls = 1 }), [new ToolsFeature(tool)]);

        var result = await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.That(AgentTestKit.AssistantText(result), Does.Contain("done"));
        Assert.That(tool.Calls, Is.EqualTo(5));
    }

    [Test]
    public async Task ZeroLimits_DisableTheLoopGuard()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Returning("search", "result");
        var model = new ScriptedToolCallClient(ToolPolicyKit.CallThenAnswer("search", 6, "done"));
        var session = ToolPolicyKit.Session(model, LoopOptions(new ToolLoopPolicy()), [new ToolsFeature(tool)]);

        await session.InvokeAsync(AgentTestKit.UserMessage("Go."), ct);

        Assert.That(tool.Calls, Is.EqualTo(6));
    }

    [Test]
    public async Task LoopGuard_IsPerTurn_SoANewTurnStartsFromZero()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var tool = ScriptedTool.Returning("search", "result");
        var model = new ScriptedToolCallClient(messages =>
        {
            // Count only this turn's results: the session keeps no history, so every request is one turn.
            var n = ScriptedToolCallClient.ToolResultTexts(messages).Count;
            return n < 2
                ? ScriptedToolCallClient.ToolCall($"c{n}", "search", new Dictionary<string, object?> { ["name"] = $"q{n}" })
                : ScriptedToolCallClient.Text("done");
        });
        var session = ToolPolicyKit.Session(model, LoopOptions(new ToolLoopPolicy { MaxCallsPerTool = 2 }), [new ToolsFeature(tool)]);

        await Assert.DoesNotThrowAsync(async () =>
        {
            await session.InvokeAsync(AgentTestKit.UserMessage("First."), ct);
            await session.InvokeAsync(AgentTestKit.UserMessage("Second."), ct);
        });
        Assert.That(tool.Calls, Is.EqualTo(4));
    }

    [Test]
    public void LoopPolicy_Validation_RejectsNegativeLimitsAndUndefinedExits()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(new ToolLoopPolicy { MaxCallsPerTool = -1 }.Validate);
            Assert.Throws<ArgumentOutOfRangeException>(new ToolLoopPolicy { MaxIdenticalToolCalls = -1 }.Validate);
            Assert.Throws<ArgumentOutOfRangeException>(new ToolLoopPolicy { ExitBehavior = (ToolLoopExitBehavior)99 }.Validate);
            Assert.DoesNotThrow(new ToolLoopPolicy { MaxCallsPerTool = 0, MaxIdenticalToolCalls = 0 }.Validate);
        });
    }

    // ---------------------------------------------------------------- AgentToolChoice

    private static async Task<OptionsRecordingClient> RunOneTurn(
        ChatClientRuntimeOptions options,
        IReadOnlyList<IAgentCapability>? capabilities = null,
        bool withTools = true)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var model = new OptionsRecordingClient(_ => ScriptedToolCallClient.Text("ok"));
        IReadOnlyList<IAgentFeature> features = withTools
            ? [new ToolsFeature(ScriptedTool.Returning("search", "r"), ScriptedTool.Returning("lookup", "r"))]
            : [];
        var session = ToolPolicyKit.Session(model, options, features, capabilities);
        await session.InvokeAsync(AgentTestKit.UserMessage("Hi."), ct);
        return model;
    }

    [Test]
    public async Task ToolChoice_Unset_SendsNoToolMode()
    {
        var model = await RunOneTurn(new ChatClientRuntimeOptions());

        Assert.That(model.ToolModes.Single(), Is.Null);
        Assert.That(model.ToolCounts.Single(), Is.EqualTo(2));
    }

    [Test]
    public async Task ToolChoice_Required_AsksTheProviderForAnyTool()
    {
        var model = await RunOneTurn(new ChatClientRuntimeOptions(), [new AgentToolChoiceCapability(AgentToolChoice.Required)]);

        Assert.That(model.ToolModes.Single(), Is.EqualTo(ChatToolMode.RequireAny));
    }

    [Test]
    public async Task ToolChoice_None_TellsTheProviderNotToCallTools()
    {
        var model = await RunOneTurn(new ChatClientRuntimeOptions(), [new AgentToolChoiceCapability(AgentToolChoice.None)]);

        Assert.That(model.ToolModes.Single(), Is.EqualTo(ChatToolMode.None));
    }

    [Test]
    public async Task ToolChoice_Auto_SendsAutoMode()
    {
        var model = await RunOneTurn(new ChatClientRuntimeOptions(), [new AgentToolChoiceCapability(AgentToolChoice.Auto)]);

        Assert.That(model.ToolModes.Single(), Is.EqualTo(ChatToolMode.Auto));
    }

    [Test]
    public async Task ToolChoice_ForTool_NamesTheRequiredTool()
    {
        var model = await RunOneTurn(new ChatClientRuntimeOptions(), [new AgentToolChoiceCapability(AgentToolChoice.ForTool("lookup"))]);

        Assert.That(model.ToolModes.Single(), Is.EqualTo(ChatToolMode.RequireSpecific("lookup")));
    }

    [Test]
    public async Task ToolChoice_RuntimeDefault_IsUsedWhenTheAgentDeclaresNone()
    {
        var model = await RunOneTurn(new ChatClientRuntimeOptions { DefaultToolChoice = AgentToolChoice.Required });

        Assert.That(model.ToolModes.Single(), Is.EqualTo(ChatToolMode.RequireAny));
    }

    [Test]
    public async Task ToolChoice_AgentDeclaration_WinsOverTheRuntimeDefault()
    {
        var model = await RunOneTurn(
            new ChatClientRuntimeOptions { DefaultToolChoice = AgentToolChoice.Required },
            [new AgentToolChoiceCapability(AgentToolChoice.None)]);

        Assert.That(model.ToolModes.Single(), Is.EqualTo(ChatToolMode.None));
    }

    [Test]
    public async Task ToolChoice_WithNoTools_SendsNoToolMode()
    {
        var model = await RunOneTurn(
            new ChatClientRuntimeOptions(),
            [new AgentToolChoiceCapability(AgentToolChoice.Required)],
            withTools: false);

        Assert.That(model.ToolModes.Single(), Is.Null);
    }

    [Test]
    public void ToolChoice_ForTool_RejectsABlankName()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() => AgentToolChoice.ForTool(" "));
            Assert.Throws<ArgumentNullException>(() => AgentToolChoice.ForTool(null!));
        });
    }

    [Test]
    public void ToolChoice_HasStableTextForms()
    {
        Assert.Multiple(() =>
        {
            Assert.That(AgentToolChoice.Auto.ToString(), Is.EqualTo("auto"));
            Assert.That(AgentToolChoice.None.ToString(), Is.EqualTo("none"));
            Assert.That(AgentToolChoice.Required.ToString(), Is.EqualTo("required"));
            Assert.That(AgentToolChoice.ForTool("lookup").ToString(), Is.EqualTo("tool:lookup"));
            var first = AgentToolChoice.ForTool("lookup");
            var second = AgentToolChoice.ForTool("lookup");
            Assert.That(ReferenceEquals(first, second), Is.False);
            Assert.That(first, Is.EqualTo(second), "Choices for the same tool must compare equal by value.");
        });
    }
}
