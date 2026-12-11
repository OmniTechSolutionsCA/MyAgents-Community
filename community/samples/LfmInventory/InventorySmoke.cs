using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Core.Tools;
using MyAgents.Runtime.Chat;

namespace LfmInventory;

internal static class InventorySmoke
{
    public static async Task<InventoryResult> RunAsync(IChatClient client, CancellationToken cancellationToken,
        string warehouse = "north")
    {
        var tool = new StockTool(warehouse);
        var measuredClient = new MeasuredChatClient(client);
        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(measuredClient);
        services.AddSingleton<IToolApprovalPolicy>(new RuleBasedToolApprovalPolicy()
            .AllowTool(StockTool.ToolName)
            .SetDefaultDecision(ToolApprovalDecision.Reject("sample", "Only the stock lookup is allowed.")));
        services.AddMyAgentsChatRuntime(options =>
        {
            options.MaxToolRoundTrips = 1;
            options.MaxOutputTokens = 192;
            options.Temperature = 0;
            options.DefaultExecutionBudget = new ExecutionBudget(MaxDuration: TimeSpan.FromSeconds(45));
        });

        await using var provider = services.BuildServiceProvider();
        await using var session = provider.GetRequiredService<IAgentSessionFactory>()
            .CreateSession("inventory", new AgentDefinition("inventory", [new StockFeature(tool)]));
        var started = Stopwatch.GetTimestamp();
        var turn = await session.InvokeAsync(
            [AgentMessage.FromText("user", $"How many units of SKU P104 are at warehouse {warehouse}?")],
            cancellationToken);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var passed = tool.Matched && turn.Telemetry.ToolCalls == 1 && measuredClient.Requests == 2
            && string.Equals(turn.Output.SingleOrDefault()?.Content.Trim(), tool.Quantity, StringComparison.Ordinal);
        return new InventoryResult(passed, elapsed, measuredClient.ElapsedMilliseconds, measuredClient.Requests,
            turn.Telemetry.ToolCalls);
    }

    private sealed class StockFeature(StockTool tool) : IAgentFeature
    {
        public void Contribute(AgentAssembly assembly)
        {
            assembly.Prompts.AddSystem(
                "Call get_stock with the requested SKU and warehouse. Return only the integer from the tool result.");
            assembly.Tools.Add(tool);
        }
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
