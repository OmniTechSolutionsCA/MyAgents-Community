using System.ClientModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;

namespace LfmInventory;

internal static class InventorySmoke
{
    public static async Task<InventoryResult> RunAsync(IChatClient client, InventoryCase scenario,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var started = Stopwatch.GetTimestamp();
        var input = InventoryInput.Route(scenario.Prompt, InventoryFeature.ProductNames);
        if (input.Clarification is { } clarification)
        {
            return new InventoryResult(scenario.Id, scenario.Category, "application",
                scenario.ExpectedCalls.Length == 0, AnswerMatches(scenario, clarification),
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, 0, 0, 0, 0, null, null,
                scenario.Prompt, scenario.ExpectedAnswer, clarification, scenario.ExpectedCalls, [], null);
        }

        var calls = new List<InventoryCall>();
        var feature = new InventoryFeature(calls, input.UsesSku);
        var measuredClient = new MeasuredChatClient(client);
        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(measuredClient);
        services.AddSingleton<IToolApprovalPolicy>(new RuleBasedToolApprovalPolicy()
            .AllowTool("find_sku")
            .AllowTool("get_stock")
            .SetDefaultDecision(ToolApprovalDecision.Reject("sample", "Only inventory lookups are allowed.")));
        services.AddMyAgentsChatRuntime(options =>
        {
            options.MaxToolRoundTrips = input.UsesSku ? 1 : 2;
            options.MaxParallelToolCalls = 1;
            options.MaxOutputTokens = 192;
            options.Temperature = 0;
            options.DefaultExecutionBudget = new ExecutionBudget(MaxDuration: TimeSpan.FromSeconds(45));
        });

        await using var provider = services.BuildServiceProvider();
        await using var session = provider.GetRequiredService<IAgentSessionFactory>()
            .CreateSession(scenario.Id, new AgentDefinition("inventory", [feature]));
        started = Stopwatch.GetTimestamp();
        AgentTurnResult? turn = null;
        string? error = null;
        try
        {
            turn = await session.InvokeAsync([AgentMessage.FromText("user", scenario.Prompt)], cancellationToken);
        }
        catch (Exception exception) when (exception is ExecutionBudgetExceededException or HttpRequestException
            or ClientResultException or InvalidOperationException)
        {
            error = exception is ExecutionBudgetExceededException budget
                ? $"ExecutionBudgetExceeded:{budget.Kind}"
                : exception.GetType().Name;
        }

        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var answer = turn is null ? "" : string.Join("\n", turn.Output.Select(message => message.Content)).Trim();
        var toolCalls = turn?.Telemetry.ToolCalls ?? calls.Count;
        var tracePassed = scenario.ExpectedCalls.Length > 0 && toolCalls == scenario.ExpectedCalls.Length
            && measuredClient.Requests == scenario.ExpectedCalls.Length + 1
            && calls.Count == scenario.ExpectedCalls.Length
            && calls.Zip(scenario.ExpectedCalls).All(pair => pair.First.Matches(pair.Second));
        return new InventoryResult(scenario.Id, scenario.Category, "model", tracePassed, AnswerMatches(scenario, answer),
            elapsed, measuredClient.ElapsedMilliseconds, feature.ToolMilliseconds, measuredClient.Requests,
            toolCalls, turn?.Telemetry.PromptTokens, turn?.Telemetry.CompletionTokens, scenario.Prompt,
            scenario.ExpectedAnswer, answer, scenario.ExpectedCalls, calls.ToArray(), error);
    }

    private static bool AnswerMatches(InventoryCase scenario, string answer)
    {
        if (scenario.Category != "clarification")
            return string.Equals(answer, scenario.ExpectedAnswer, StringComparison.Ordinal);

        var field = scenario.ExpectedAnswer == "product" ? "product|sku|item" : "warehouse|location";
        return answer.EndsWith('?')
            && Regex.IsMatch(answer, $@"\b(?:{field})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private sealed class MeasuredChatClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        public int Requests { get; private set; }
        public double ElapsedMilliseconds { get; private set; }

        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Requests++;
            var started = Stopwatch.GetTimestamp();
            try
            {
                return await base.GetResponseAsync(messages, options, cancellationToken);
            }
            finally
            {
                ElapsedMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
        }
    }
}
