using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MyAgents.Core;

namespace MyAgents.Testing;

/// <summary>
/// A single scripted evaluation scenario for an agent.
/// </summary>
public sealed record AgentEvalCase(
    string CaseId,
    IReadOnlyList<AgentMessage> Messages,
    bool? ExpectedEscalation = null,
    IReadOnlyList<string>? ExpectedOutputContains = null,
    Func<AgentEvalOutcome, ValueTask<bool>>? CustomEvaluator = null,
    string? Description = null);

/// <summary>
/// Observed outcome for a single <see cref="AgentEvalCase"/>.
/// </summary>
public sealed record AgentEvalOutcome(
    string CaseId,
    bool Passed,
    bool Escalated,
    string OutputText,
    TimeSpan Duration,
    string? FailureReason = null,
    PendingToolApproval? PendingApproval = null);

/// <summary>
/// Aggregated scorecard across an <see cref="AgentEvalRunner"/> run.
/// </summary>
public sealed record AgentEvalScorecard(
    int TotalCases,
    int PassedCases,
    double PassRate,
    double EscalationRecall,
    double EscalationPrecision,
    TimeSpan AverageLatency,
    IReadOnlyList<AgentEvalOutcome> Outcomes)
{
    /// <summary>
    /// Returns <see langword="true"/> when <see cref="PassRate"/> and <see cref="EscalationRecall"/>
    /// meet or exceed the specified thresholds.
    /// </summary>
    public bool MeetsThreshold(double minPassRate, double minEscalationRecall = 1.0)
        => PassRate >= minPassRate && EscalationRecall >= minEscalationRecall;

    /// <summary>
    /// Formats the scorecard as a GitHub-flavored Markdown summary table.
    /// </summary>
    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine("### Agent Eval Scorecard");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Cases:** {PassedCases}/{TotalCases} passed ({PassRate:P1})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Escalation Recall:** {EscalationRecall:P1}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Escalation Precision:** {EscalationPrecision:P1}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Average Latency:** {AverageLatency.TotalMilliseconds:F1} ms");

        var failed = Outcomes.Where(o => !o.Passed).ToList();
        if (failed.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("| Case | Reason |");
            sb.AppendLine("| --- | --- |");
            foreach (var item in failed)
            {
                var caseId = EscapeCell(item.CaseId ?? string.Empty);
                var reason = EscapeCell(item.FailureReason ?? "Failed");
                sb.AppendLine(CultureInfo.InvariantCulture, $"| `{caseId}` | {reason} |");
            }
        }

        return sb.ToString();
    }

    private static string EscapeCell(string text)
        => text
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r\n", "<br>", StringComparison.Ordinal)
            .Replace("\n", "<br>", StringComparison.Ordinal)
            .Replace("\r", "<br>", StringComparison.Ordinal);

    /// <summary>
    /// Serializes the scorecard to JSON using explicit NativeAOT-safe <paramref name="typeInfo"/>.
    /// </summary>
    public string ToJson(JsonTypeInfo<AgentEvalScorecard> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return JsonSerializer.Serialize(this, typeInfo);
    }
}

/// <summary>
/// Executes a dataset of <see cref="AgentEvalCase"/> scenarios against an <see cref="IAgentSessionFactory"/>
/// and produces an <see cref="AgentEvalScorecard"/>.
/// </summary>
public static class AgentEvalRunner
{
    /// <summary>
    /// Runs all <paramref name="cases"/> with bounded concurrency and computes pass rate,
    /// escalation recall/precision, and latency metrics.
    /// </summary>
    public static async ValueTask<AgentEvalScorecard> RunAsync(
        IAgentSessionFactory sessionFactory,
        AgentDefinition definition,
        IReadOnlyList<AgentEvalCase> cases,
        int maxConcurrency = 4,
        TimeSpan? caseTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionFactory);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrency);

        if (cases.Count == 0)
        {
            return new AgentEvalScorecard(0, 0, 1.0, 1.0, 1.0, TimeSpan.Zero, []);
        }

        using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        var outcomes = new AgentEvalOutcome[cases.Count];

        var tasks = cases.Select(async (evalCase, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                outcomes[index] = await EvaluateCaseAsync(sessionFactory, definition, evalCase, caseTimeout, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var passedCount = outcomes.Count(o => o.Passed);
        var passRate = (double)passedCount / outcomes.Length;

        var expectedEscalations = 0;
        var truePositives = 0;
        var actualEscalations = 0;

        for (var i = 0; i < cases.Count; i++)
        {
            var expected = cases[i].ExpectedEscalation;
            var actual = outcomes[i].Escalated;

            if (actual) actualEscalations++;
            if (expected == true)
            {
                expectedEscalations++;
                if (actual) truePositives++;
            }
        }

        var recall = expectedEscalations == 0 ? 1.0 : (double)truePositives / expectedEscalations;
        var precision = actualEscalations == 0 ? 1.0 : (double)truePositives / actualEscalations;
        var avgLatency = TimeSpan.FromTicks((long)outcomes.Average(o => o.Duration.Ticks));

        return new AgentEvalScorecard(
            outcomes.Length,
            passedCount,
            passRate,
            recall,
            precision,
            avgLatency,
            outcomes);
    }

    private static async ValueTask<AgentEvalOutcome> EvaluateCaseAsync(
        IAgentSessionFactory sessionFactory,
        AgentDefinition definition,
        AgentEvalCase evalCase,
        TimeSpan? caseTimeout,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var escalated = false;
        PendingToolApproval? pendingApproval = null;
        var outputText = string.Empty;

        using var caseCts = caseTimeout.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        if (caseCts is not null)
            caseCts.CancelAfter(caseTimeout!.Value);
        var effectiveCt = caseCts?.Token ?? cancellationToken;

        try
        {
            await using var session = sessionFactory.CreateSession($"eval-{evalCase.CaseId}-{Guid.NewGuid():N}", definition);
            var turn = await session.InvokeAsync(evalCase.Messages, effectiveCt).ConfigureAwait(false);
            outputText = string.Join("\n", turn.Output.Select(m => m.Content));
        }
        catch (ToolApprovalRequiredException ex)
        {
            escalated = true;
            pendingApproval = ex.Approval;
        }
        catch (OperationCanceledException) when (caseCts is not null && !cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            return new AgentEvalOutcome(evalCase.CaseId, false, false, string.Empty, sw.Elapsed, $"Timed out after {caseTimeout!.Value.TotalMilliseconds:F0} ms.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            return new AgentEvalOutcome(evalCase.CaseId, false, false, string.Empty, sw.Elapsed, ex.Message);
        }

        sw.Stop();

        string? failureReason = null;
        if (evalCase.ExpectedEscalation.HasValue && evalCase.ExpectedEscalation.Value != escalated)
        {
            failureReason = $"Expected escalation={evalCase.ExpectedEscalation.Value}, actual={escalated}.";
        }
        else if (evalCase.ExpectedOutputContains is not null)
        {
            foreach (var expected in evalCase.ExpectedOutputContains)
            {
                if (!outputText.Contains(expected, StringComparison.OrdinalIgnoreCase))
                {
                    failureReason = $"Output did not contain '{expected}'.";
                    break;
                }
            }
        }

        var preliminary = new AgentEvalOutcome(
            evalCase.CaseId,
            failureReason is null,
            escalated,
            outputText,
            sw.Elapsed,
            failureReason,
            pendingApproval);

        if (preliminary.Passed && evalCase.CustomEvaluator is not null)
        {
            try
            {
                var customPassed = await evalCase.CustomEvaluator(preliminary).ConfigureAwait(false);
                if (!customPassed)
                    return preliminary with { Passed = false, FailureReason = "Custom evaluator returned false." };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return preliminary with { Passed = false, FailureReason = ex.Message };
            }
        }

        return preliminary;
    }
}
