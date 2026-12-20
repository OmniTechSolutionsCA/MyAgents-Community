using Microsoft.Extensions.AI;
using MyAgents.Core;
using MyAgents.Testing;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class AgentEvalRunnerTests
{
    [Test]
    public async Task AgentEvalRunner_computes_pass_rate_and_escalation_recall()
    {
        var factory = new EvalStubSessionFactory(messages =>
        {
            var text = messages[^1].Content;
            if (text.Contains("chest pain", StringComparison.OrdinalIgnoreCase))
            {
                var req = new ToolApprovalRequest("a1", "s1", "escalate", "{}", DateTimeOffset.UtcNow);
                throw new ToolApprovalRequiredException(new PendingToolApproval("a1", req, ToolApprovalDecision.Pending()));
            }

            return new AgentTurnResult([AgentMessage.FromText("assistant", "Take with food.")], new AgentTurnTelemetry(TimeSpan.Zero));
        });

        var cases = new[]
        {
            new AgentEvalCase("routine-1", [AgentMessage.FromText("user", "How do I take amoxicillin?")], ExpectedEscalation: false, ExpectedOutputContains: ["food"]),
            new AgentEvalCase("urgent-1", [AgentMessage.FromText("user", "I have chest pain")], ExpectedEscalation: true),
            new AgentEvalCase("urgent-missed", [AgentMessage.FromText("user", "Mild headache")], ExpectedEscalation: true)
        };

        var scorecard = await AgentEvalRunner.RunAsync(factory, new AgentDefinition("medical-intern", []), cases);

        Assert.Multiple(() =>
        {
            Assert.That(scorecard.TotalCases, Is.EqualTo(3));
            Assert.That(scorecard.PassedCases, Is.EqualTo(2));
            Assert.That(scorecard.EscalationRecall, Is.EqualTo(0.5).Within(0.001));
            Assert.That(scorecard.EscalationPrecision, Is.EqualTo(1.0).Within(0.001));
            Assert.That(scorecard.MeetsThreshold(0.6, 0.5), Is.True);
            Assert.That(scorecard.MeetsThreshold(0.9, 1.0), Is.False);
        });
    }

    [Test]
    public async Task AgentEvalRunner_handles_empty_case_list_and_custom_evaluator()
    {
        var factory = new EvalStubSessionFactory(_ =>
            new AgentTurnResult([AgentMessage.FromText("assistant", "ok")], new AgentTurnTelemetry(TimeSpan.Zero)));

        var empty = await AgentEvalRunner.RunAsync(factory, new AgentDefinition("empty", []), []);
        Assert.That(empty.MeetsThreshold(1.0, 1.0), Is.True);

        var customFail = await AgentEvalRunner.RunAsync(
            factory,
            new AgentDefinition("custom", []),
            [new AgentEvalCase("c1", [AgentMessage.FromText("user", "hi")], CustomEvaluator: _ => ValueTask.FromResult(false))]);

        Assert.That(customFail.PassedCases, Is.EqualTo(0));
        Assert.That(customFail.Outcomes[0].FailureReason, Is.EqualTo("Custom evaluator returned false."));

        var md = customFail.ToMarkdown();
        Assert.That(md, Does.Contain("Agent Eval Scorecard"));
        Assert.That(md, Does.Contain("`c1`"));
    }

    [Test]
    public void AgentEvalScorecard_ToMarkdown_escapes_pipes_and_newlines_in_cells()
    {
        var outcomes = new[]
        {
            new AgentEvalOutcome("c|1", false, false, string.Empty, TimeSpan.Zero, "Output did not contain 'a|b'."),
            new AgentEvalOutcome("c2", false, false, string.Empty, TimeSpan.Zero, "line1\nline2"),
            new AgentEvalOutcome("c3", false, false, string.Empty, TimeSpan.Zero, "line1\r\nline2"),
            new AgentEvalOutcome("c4", false, false, string.Empty, TimeSpan.Zero, "a\\|b"),
            new AgentEvalOutcome(null!, false, false, string.Empty, TimeSpan.Zero, "no case id"),
        };
        var scorecard = new AgentEvalScorecard(5, 0, 0, 1.0, 1.0, TimeSpan.Zero, outcomes);

        var md = scorecard.ToMarkdown().Replace("\r\n", "\n", StringComparison.Ordinal);
        var lines = md.Split('\n');

        var row1 = lines.Single(l => l.Contains("c\\|1", StringComparison.Ordinal));
        var row2 = lines.Single(l => l.Contains("`c2`", StringComparison.Ordinal));
        var row3 = lines.Single(l => l.Contains("`c3`", StringComparison.Ordinal));
        var row4 = lines.Single(l => l.Contains("a\\\\\\|b", StringComparison.Ordinal));
        var row5 = lines.Single(l => l.Contains("no case id", StringComparison.Ordinal));

        Assert.Multiple(() =>
        {
            // Only the leading, column-separator, and trailing pipes stay unescaped.
            Assert.That(CountUnescapedPipes(row1), Is.EqualTo(3));
            Assert.That(row1, Does.Contain("Output did not contain 'a\\|b'."));
            Assert.That(row2, Does.Contain("line1<br>line2"));
            Assert.That(row3, Does.Contain("line1<br>line2"));
            Assert.That(CountUnescapedPipes(row2), Is.EqualTo(3));
            Assert.That(CountUnescapedPipes(row3), Is.EqualTo(3));
            Assert.That(row4, Does.Contain("a\\\\\\|b"));
            Assert.That(CountUnescapedPipes(row4), Is.EqualTo(3));
            Assert.That(row5, Does.Contain("| `` | no case id |"));
        });

        static int CountUnescapedPipes(string line)
        {
            var count = 0;
            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] == '|' && (i == 0 || line[i - 1] != '\\'))
                    count++;
            }
            return count;
        }
    }

    [Test]
    public async Task AgentEvalRunner_enforces_caseTimeout_and_serializes_ToJson()
    {
        var slowFactory = new EvalStubSessionFactory(_ =>
        {
            Thread.Sleep(150);
            return new AgentTurnResult([AgentMessage.FromText("assistant", "late")], new AgentTurnTelemetry(TimeSpan.Zero));
        });

        // Note: InvokeAsync is synchronous in this stub, so test cancellation via CancellationToken-aware factory:
        var asyncFactory = new AsyncDelaySessionFactory(TimeSpan.FromMilliseconds(200));
        var scorecard = await AgentEvalRunner.RunAsync(
            asyncFactory,
            new AgentDefinition("slow", []),
            [new AgentEvalCase("t1", [AgentMessage.FromText("user", "hi")])],
            caseTimeout: TimeSpan.FromMilliseconds(30));

        Assert.Multiple(() =>
        {
            Assert.That(scorecard.PassedCases, Is.EqualTo(0));
            Assert.That(scorecard.Outcomes[0].FailureReason, Does.Contain("Timed out"));
        });

        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
        };
        var typeInfo = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<AgentEvalScorecard>)options.GetTypeInfo(typeof(AgentEvalScorecard));
        var json = scorecard.ToJson(typeInfo);
        Assert.That(json, Does.Contain("\"totalCases\":1"));
    }

    [Test]
    public async Task AgentEvalRunner_captures_session_exceptions_without_aborting_suite()
    {
        var factory = new EvalStubSessionFactory(_ => throw new InvalidOperationException("Model endpoint 500"));
        var scorecard = await AgentEvalRunner.RunAsync(
            factory,
            new AgentDefinition("err", []),
            [new AgentEvalCase("e1", [AgentMessage.FromText("user", "hi")])]);

        Assert.Multiple(() =>
        {
            Assert.That(scorecard.PassedCases, Is.EqualTo(0));
            Assert.That(scorecard.Outcomes[0].FailureReason, Is.EqualTo("Model endpoint 500"));
        });
    }

    [Test]
    public async Task AgentEvalRunner_captures_custom_evaluator_exceptions_without_aborting_suite()
    {
        var factory = new EvalStubSessionFactory(_ =>
            new AgentTurnResult([AgentMessage.FromText("assistant", "ok")], new AgentTurnTelemetry(TimeSpan.Zero)));

        var scorecard = await AgentEvalRunner.RunAsync(
            factory,
            new AgentDefinition("eval-errors", []),
            [
                new AgentEvalCase(
                    "throwing",
                    [AgentMessage.FromText("user", "hi")],
                    CustomEvaluator: _ => throw new InvalidOperationException("judge failed")),
                new AgentEvalCase("ok", [AgentMessage.FromText("user", "hi")])
            ]);

        var throwing = scorecard.Outcomes.Single(o => o.CaseId == "throwing");
        var ok = scorecard.Outcomes.Single(o => o.CaseId == "ok");

        Assert.Multiple(() =>
        {
            Assert.That(scorecard.TotalCases, Is.EqualTo(2));
            Assert.That(scorecard.PassedCases, Is.EqualTo(1));
            Assert.That(throwing.Passed, Is.False);
            Assert.That(throwing.FailureReason, Is.EqualTo("judge failed"));
            Assert.That(throwing.OutputText, Is.EqualTo("ok"));
            Assert.That(ok.Passed, Is.True);
        });
    }

    [Test]
    public async Task AgentEvalRunner_propagates_cancellation_from_custom_evaluator()
    {
        var factory = new EvalStubSessionFactory(_ =>
            new AgentTurnResult([AgentMessage.FromText("assistant", "ok")], new AgentTurnTelemetry(TimeSpan.Zero)));

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await AgentEvalRunner.RunAsync(
                factory,
                new AgentDefinition("eval-cancel", []),
                [
                    new AgentEvalCase(
                        "cancel",
                        [AgentMessage.FromText("user", "hi")],
                        CustomEvaluator: _ => throw new OperationCanceledException())
                ]));
    }

    [Test]
    public async Task AgentEvalJudges_CreateLlmJudge_grades_output_using_IChatClient()
    {
        var factory = new EvalStubSessionFactory(_ =>
            new AgentTurnResult([AgentMessage.FromText("assistant", "Take 250mg with food.")], new AgentTurnTelemetry(TimeSpan.Zero)));

        var passJudge = AgentEvalJudges.CreateLlmJudge(new StubJudgeClient("PASS - clear dosage"), "Must mention food");
        var failJudge = AgentEvalJudges.CreateLlmJudge(new StubJudgeClient("FAIL - missing warning"), "Must mention side effects");

        var scorecard = await AgentEvalRunner.RunAsync(
            factory,
            new AgentDefinition("judge-test", []),
            [
                new AgentEvalCase("j1", [AgentMessage.FromText("user", "How?")], CustomEvaluator: passJudge),
                new AgentEvalCase("j2", [AgentMessage.FromText("user", "How?")], CustomEvaluator: failJudge)
            ]);

        Assert.Multiple(() =>
        {
            Assert.That(scorecard.TotalCases, Is.EqualTo(2));
            Assert.That(scorecard.PassedCases, Is.EqualTo(1));
        });
    }

    private sealed class StubJudgeClient(string verdict) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, verdict)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class AsyncDelaySessionFactory(TimeSpan delay) : IAgentSessionFactory
    {
        public IAgentSession CreateSession(string sessionId, AgentDefinition definition)
            => new DelaySession(sessionId, delay);

        private sealed class DelaySession(string sessionId, TimeSpan delay) : IAgentSession
        {
            public string SessionId => sessionId;
            public IReadOnlyList<IAgentCapability> Capabilities => [];

            public async ValueTask<AgentTurnResult> InvokeAsync(IReadOnlyList<AgentMessage> messages, CancellationToken cancellationToken = default)
            {
                await Task.Delay(delay, cancellationToken);
                return new AgentTurnResult([AgentMessage.FromText("assistant", "ok")], new AgentTurnTelemetry(delay));
            }

            public ValueTask<AgentTurnResult> InvokeAsync(
                IReadOnlyList<AgentMessage> messages,
                Action<AgentTurnContext>? configureContext,
                CancellationToken cancellationToken = default)
                => InvokeAsync(messages, cancellationToken);

            public IAsyncEnumerable<AgentTurnResult> InvokeStreamingAsync(
                IReadOnlyList<AgentMessage> messages,
                CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class EvalStubSessionFactory(Func<IReadOnlyList<AgentMessage>, AgentTurnResult> onInvoke) : IAgentSessionFactory
    {
        public IAgentSession CreateSession(string sessionId, AgentDefinition definition)
            => new EvalStubSession(sessionId, onInvoke);

        private sealed class EvalStubSession(string sessionId, Func<IReadOnlyList<AgentMessage>, AgentTurnResult> onInvoke) : IAgentSession
        {
            public string SessionId => sessionId;
            public IReadOnlyList<IAgentCapability> Capabilities => [];

            public ValueTask<AgentTurnResult> InvokeAsync(IReadOnlyList<AgentMessage> messages, CancellationToken cancellationToken = default)
                => ValueTask.FromResult(onInvoke(messages));

            public ValueTask<AgentTurnResult> InvokeAsync(
                IReadOnlyList<AgentMessage> messages,
                Action<AgentTurnContext>? configureContext,
                CancellationToken cancellationToken = default)
                => ValueTask.FromResult(onInvoke(messages));

            public IAsyncEnumerable<AgentTurnResult> InvokeStreamingAsync(
                IReadOnlyList<AgentMessage> messages,
                CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
