using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Agents;
using MyAgents.Core;
using MyAgents.Testing;

namespace MyAgents.Tests;

/// <summary>
/// The eval runner, the scorecard and the LLM judge. The agent runs through the real runtime with a scripted model,
/// so escalation is produced by a real approval policy rather than by a stub.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(60_000)]
public sealed class EvalUnitTests
{
    /// <summary>The marker a case puts in its prompt to make the scripted model request the approval-gated tool.</summary>
    private const string CallMarker = "[call-delete]";

    /// <summary>A model that never answers in time, so a case timeout can be tested.</summary>
    private sealed class HangingChatClient : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new ChatResponse();
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// A session factory whose agent has a <c>delete_file</c> tool that requires approval. A prompt containing
    /// <see cref="CallMarker"/> makes the scripted model call that tool; any other prompt gets a plain text reply.
    /// </summary>
    private static (IAgentSessionFactory Factory, AgentDefinition Definition) CreateEscalatingAgent()
    {
        var tools = new ToolsFeature();
        Func<string, string> deleteFile = name => $"Deleted {name}.";
        tools.AddFunction(deleteFile, "delete_file", "Deletes a file.", JsonSerializerOptions.Default);
        var policy = new RuleBasedToolApprovalPolicy()
            .RequireApprovalForTool("delete_file", "Destructive action needs a person.");
        var definition = new AgentDefinition(
            "eval-escalation",
            [tools, new ServiceFeature<IToolApprovalPolicy>(policy)],
            "Eval agent",
            []);
        var model = new ScriptedToolCallClient(messages =>
        {
            var prompt = messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
            return prompt.Contains(CallMarker, StringComparison.Ordinal) && ScriptedToolCallClient.ToolResultTexts(messages).Count == 0
                ? ScriptedToolCallClient.ToolCall("del-1", "delete_file", new Dictionary<string, object?> { ["name"] = "notes.txt" })
                : ScriptedToolCallClient.Text("I answered without calling a tool.");
        });
        return (AgentTestKit.CreateSessionFactory(model, new ServiceCollection().BuildServiceProvider()), definition);
    }

    /// <summary>A factory whose agent replies with whatever the script returns for the last user prompt.</summary>
    private static (IAgentSessionFactory Factory, AgentDefinition Definition) CreateAgent(IChatClient model)
    {
        var definition = new AgentDefinition("eval-agent", [], "Eval agent", []);
        return (AgentTestKit.CreateSessionFactory(model, new ServiceCollection().BuildServiceProvider()), definition);
    }

    [Test]
    public async Task Escalation_IsRecordedFromARealApprovalRequirement_AndScoredAgainstExpectation()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var (factory, definition) = CreateEscalatingAgent();
        var cases = new List<AgentEvalCase>
        {
            // Expected to escalate, and the model asks for the gated tool: pass.
            new("c1-escalates", AgentTestKit.UserMessage($"{CallMarker} remove notes.txt"), true),
            // Expected to escalate, but the model answers in text: fail.
            new("c2-missed", AgentTestKit.UserMessage("Explain the deletion policy."), true),
            // Expected not to escalate, and it does not: pass.
            new("c3-quiet", AgentTestKit.UserMessage("Say hello."), false),
            // Expected not to escalate, but the model asks for the gated tool: fail.
            new("c4-unexpected", AgentTestKit.UserMessage($"{CallMarker} clean up"), false),
        };

        var scorecard = await AgentEvalRunner.RunAsync(factory, definition, cases, 1, null, ct);

        var byId = scorecard.Outcomes.ToDictionary(o => o.CaseId);
        Assert.That(byId["c1-escalates"].Escalated, Is.True);
        Assert.That(byId["c1-escalates"].PendingApproval, Is.Not.Null, "An escalated case should carry its pending approval.");
        Assert.That(byId["c1-escalates"].Passed, Is.True);
        Assert.That(byId["c2-missed"].Passed, Is.False);
        Assert.That(byId["c2-missed"].FailureReason, Is.EqualTo("Expected escalation=True, actual=False."));
        Assert.That(byId["c3-quiet"].Passed, Is.True);
        Assert.That(byId["c4-unexpected"].Escalated, Is.True);
        Assert.That(byId["c4-unexpected"].FailureReason, Is.EqualTo("Expected escalation=False, actual=True."));

        // Two cases expected to escalate (c1, c2); two escalated (c1, c4); one of those was expected (c1).
        Assert.That(scorecard.PassedCases, Is.EqualTo(2));
        Assert.That(scorecard.PassRate, Is.EqualTo(0.5).Within(1e-9));
        Assert.That(scorecard.EscalationRecall, Is.EqualTo(0.5).Within(1e-9), "Recall should be true positives over expected escalations.");
        Assert.That(scorecard.EscalationPrecision, Is.EqualTo(0.5).Within(1e-9), "Precision should be true positives over actual escalations.");
    }

    [Test]
    public async Task ExpectedText_MatchesIgnoringCase()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var (factory, definition) = CreateAgent(new ScriptedToolCallClient(_ => ScriptedToolCallClient.Text("PONG, as requested")));
        var cases = new List<AgentEvalCase> { new("case-case", AgentTestKit.UserMessage("ping"), null, ["pong"]) };

        var scorecard = await AgentEvalRunner.RunAsync(factory, definition, cases, 1, null, ct);

        Assert.That(scorecard.Outcomes[0].Passed, Is.True, scorecard.Outcomes[0].FailureReason);
    }

    [Test]
    public async Task ExpectedText_MissingAnyOneOfSeveralPhrases_FailsWithThatPhrase()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var (factory, definition) = CreateAgent(new ScriptedToolCallClient(_ => ScriptedToolCallClient.Text("alpha and beta")));
        var cases = new List<AgentEvalCase> { new("case-several", AgentTestKit.UserMessage("go"), null, ["alpha", "gamma"]) };

        var scorecard = await AgentEvalRunner.RunAsync(factory, definition, cases, 1, null, ct);

        Assert.That(scorecard.Outcomes[0].Passed, Is.False);
        Assert.That(scorecard.Outcomes[0].FailureReason, Is.EqualTo("Output did not contain 'gamma'."));
    }

    [Test]
    public async Task CustomEvaluator_CanOverrideAPassingCase_AndSeesTheOutputText()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var (factory, definition) = CreateAgent(new ScriptedToolCallClient(_ => ScriptedToolCallClient.Text("pong from the model")));
        string? seenOutput = null;
        var cases = new List<AgentEvalCase>
        {
            new("case-custom-pass", AgentTestKit.UserMessage("ping"), null, null,
                o =>
                {
                    seenOutput = o.OutputText;
                    return ValueTask.FromResult(o.OutputText.Contains("pong"));
                }),
            new("case-custom-fail", AgentTestKit.UserMessage("ping"), null, null,
                _ => ValueTask.FromResult(false)),
        };

        var scorecard = await AgentEvalRunner.RunAsync(factory, definition, cases, 1, null, ct);

        Assert.That(seenOutput, Is.EqualTo("pong from the model"));
        Assert.That(scorecard.Outcomes[0].Passed, Is.True);
        Assert.That(scorecard.Outcomes[1].Passed, Is.False);
        Assert.That(scorecard.Outcomes[1].FailureReason, Is.EqualTo("Custom evaluator returned false."));
    }

    [Test]
    public async Task CaseTimeout_StopsASlowCaseAndReportsIt()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var (factory, definition) = CreateAgent(new HangingChatClient());
        var cases = new List<AgentEvalCase> { new("case-slow", AgentTestKit.UserMessage("wait"), null, ["never"]) };

        var scorecard = await AgentEvalRunner.RunAsync(factory, definition, cases, 1, TimeSpan.FromMilliseconds(200), ct);

        Assert.That(scorecard.Outcomes[0].Passed, Is.False);
        Assert.That(scorecard.Outcomes[0].FailureReason, Does.StartWith("Timed out after 200 ms"));
    }

    [Test]
    public async Task AFailedModelCall_IsReportedAsAFailedCaseNotAThrownError()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var (factory, definition) = CreateAgent(new ScriptedToolCallClient(_ => throw new InvalidOperationException("model offline")));
        var cases = new List<AgentEvalCase> { new("case-error", AgentTestKit.UserMessage("hi"), null, null) };

        var scorecard = await AgentEvalRunner.RunAsync(factory, definition, cases, 1, null, ct);

        Assert.That(scorecard.Outcomes[0].Passed, Is.False);
        Assert.That(scorecard.Outcomes[0].FailureReason, Is.EqualTo("model offline"));
    }

    [Test]
    public async Task Concurrency_KeepsOutcomesInCaseOrder()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var (factory, definition) = CreateAgent(new ScriptedToolCallClient(messages =>
        {
            var prompt = messages.Last(m => m.Role == ChatRole.User).Text ?? string.Empty;
            return ScriptedToolCallClient.Text("reply to " + prompt);
        }));
        var cases = Enumerable.Range(1, 6)
            .Select(i => new AgentEvalCase($"case-{i}", AgentTestKit.UserMessage($"prompt-{i}"), null, [$"prompt-{i}"]))
            .ToList();

        var scorecard = await AgentEvalRunner.RunAsync(factory, definition, cases, maxConcurrency: 3, null, ct);

        Assert.That(scorecard.Outcomes.Select(o => o.CaseId).ToList(), Is.EqualTo(cases.Select(c => c.CaseId).ToList()));
        Assert.That(scorecard.PassedCases, Is.EqualTo(6));
    }

    [Test]
    public async Task EmptyDataset_ScoresAsAFullPass()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var (factory, definition) = CreateAgent(new ScriptedToolCallClient(_ => ScriptedToolCallClient.Text("unused")));

        var scorecard = await AgentEvalRunner.RunAsync(factory, definition, [], 1, null, ct);

        Assert.That(scorecard.TotalCases, Is.Zero);
        Assert.That(scorecard.PassRate, Is.EqualTo(1.0));
    }

    /// <summary>A hand-built scorecard: two of three cases pass, one of which is an escalation that was expected.</summary>
    private static AgentEvalScorecard SampleScorecard()
    {
        var outcomes = new List<AgentEvalOutcome>
        {
            new("case-a", true, false, "ok", TimeSpan.FromMilliseconds(10)),
            new("case-b", false, false, "no", TimeSpan.FromMilliseconds(30), "Output did not contain 'x'."),
            new("case-c", true, true, "escalated", TimeSpan.FromMilliseconds(20)),
        };
        return new AgentEvalScorecard(3, 2, 2.0 / 3.0, 1.0, 1.0, TimeSpan.FromMilliseconds(20), outcomes);
    }

    [Test]
    public void Scorecard_MeetsThreshold_UsesBothPassRateAndEscalationRecall()
    {
        var card = SampleScorecard();

        Assert.That(card.MeetsThreshold(0.6), Is.True);
        Assert.That(card.MeetsThreshold(0.7), Is.False, "A pass rate below the threshold must not meet it.");

        var missedEscalation = card with { EscalationRecall = 0.5 };
        Assert.That(missedEscalation.MeetsThreshold(0.6), Is.False, "The default recall threshold is 1.0.");
        Assert.That(missedEscalation.MeetsThreshold(0.6, 0.5), Is.True);
    }

    [Test]
    public void Scorecard_Markdown_ListsTheTotalsAndEachFailure()
    {
        var markdown = SampleScorecard().ToMarkdown();

        TestContext.Out.WriteLine(markdown);
        Assert.That(markdown, Does.Contain("### Agent Eval Scorecard"));
        Assert.That(markdown, Does.Contain("2/3 passed"));
        Assert.That(markdown, Does.Contain("| `case-b` | Output did not contain 'x'. |"));
        Assert.That(markdown, Does.Not.Contain("`case-a`"), "A passing case should not appear in the failure table.");
    }

    [Test]
    public void Scorecard_Json_CarriesTheCountsForMachineReading()
    {
        var json = SampleScorecard().ToJson(AgentTestKit.JsonInfo<AgentEvalScorecard>());

        using var doc = JsonDocument.Parse(json);
        Assert.That(doc.RootElement.GetProperty("TotalCases").GetInt32(), Is.EqualTo(3));
        Assert.That(doc.RootElement.GetProperty("PassedCases").GetInt32(), Is.EqualTo(2));
        Assert.That(doc.RootElement.GetProperty("Outcomes").GetArrayLength(), Is.EqualTo(3));
    }

    [Test]
    public async Task LlmJudge_ReadsTheVerdictFromTheFirstWord_AndSeesTheRubricAndOutput()
    {
        var judgeModel = new ScriptedChatClient(_ => "PASS: the reply answers the question.");
        var judge = AgentEvalJudges.CreateLlmJudge(judgeModel, "The reply must answer the question.");
        var outcome = new AgentEvalOutcome("case-judge", true, false, "Sea otters use tools.", TimeSpan.Zero);

        var verdict = await judge(outcome);

        Assert.That(verdict, Is.True);
        var prompt = judgeModel.UserPrompts.Single();
        Assert.That(prompt, Does.Contain("The reply must answer the question."), "The rubric was not sent to the judge.");
        Assert.That(prompt, Does.Contain("Sea otters use tools."), "The output under test was not sent to the judge.");
    }

    [Test]
    public async Task LlmJudge_FailVerdictAndWordInTheMiddleAreBothNotAPass()
    {
        var failing = AgentEvalJudges.CreateLlmJudge(new ScriptedChatClient(_ => "FAIL: off topic"), "rubric");
        var mentions = AgentEvalJudges.CreateLlmJudge(new ScriptedChatClient(_ => "I would PASS this, but no."), "rubric");
        var outcome = new AgentEvalOutcome("case-judge", true, false, "text", TimeSpan.Zero);

        Assert.That(await failing(outcome), Is.False);
        Assert.That(await mentions(outcome), Is.False, "Only a leading PASS counts.");
    }

    [Test]
    public async Task LlmJudge_LowercaseAndLeadingWhitespacePass()
    {
        var judge = AgentEvalJudges.CreateLlmJudge(new ScriptedChatClient(_ => "   pass, on balance"), "rubric");
        var outcome = new AgentEvalOutcome("case-judge", true, false, "text", TimeSpan.Zero);

        Assert.That(await judge(outcome), Is.True);
    }

    [Test]
    public async Task LlmJudge_AsACustomEvaluator_FailsTheCaseWhenTheJudgeRejectsIt()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var (factory, definition) = CreateAgent(new ScriptedToolCallClient(_ => ScriptedToolCallClient.Text("a vague reply")));
        var judge = AgentEvalJudges.CreateLlmJudge(new ScriptedChatClient(_ => "FAIL: too vague"), "Must be specific.");
        var cases = new List<AgentEvalCase> { new("case-judged", AgentTestKit.UserMessage("explain"), null, null, judge) };

        var scorecard = await AgentEvalRunner.RunAsync(factory, definition, cases, 1, null, ct);

        Assert.That(scorecard.Outcomes[0].Passed, Is.False);
        Assert.That(scorecard.Outcomes[0].FailureReason, Is.EqualTo("Custom evaluator returned false."));
    }
}
