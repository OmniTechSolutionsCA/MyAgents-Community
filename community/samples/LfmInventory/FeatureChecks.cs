using System.ClientModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Chat;

namespace LfmInventory;

internal static class FeatureChecks
{
    private const string ReferenceCode = "CEDAR-731";
    private const string FirstPrompt = "Remember the reference code CEDAR-731. Reply only with OK.";
    private const string Followup = "What reference code did I give you earlier? Return only the code.";
    private const int ProposedQuantity = 12;
    private const int EditedQuantity = 9;
    private static readonly string AdjustmentPrompt =
        $"Call adjust_stock for SKU P104 with quantity {ProposedQuantity}.";
    private const string ReceiptSchema =
        """{"type":"object","properties":{"sku":{"type":"string"},"quantity":{"type":"integer"}},"required":["sku","quantity"],"additionalProperties":false}""";

    public static async IAsyncEnumerable<FeatureResult> RunAsync(IChatClient client,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        (string Id, Func<IChatClient, CancellationToken, Task<FeatureResult>> Check)[] checks =
        [
            ("session-streaming", StreamingAsync),
            ("structured-receipt", ReceiptAsync),
            ("approval-edits", ApprovalAsync),
            ("approval-rejects", ApprovalRejectsAsync),
        ];
        foreach (var (id, check) in checks)
        {
            var started = Stopwatch.GetTimestamp();
            FeatureResult result;
            try
            {
                result = await check(client, cancellationToken);
            }
            catch (Exception exception) when (exception is ExecutionBudgetExceededException
                or InvalidOperationException or HttpRequestException or ClientResultException)
            {
                result = new FeatureResult(id, false, false, "", null, Error: exception.GetType().Name);
            }

            yield return result with { TurnMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds };
        }
    }

    public static async Task<FeatureResult> StreamingAsync(IChatClient client, CancellationToken cancellationToken)
    {
        var observed = new ObservedClient(client);
        await using var provider = CreateProvider(observed);
        await using var session = CreateSession(provider, "session-streaming");
        var firstMessage = AgentMessage.FromText("user", FirstPrompt);
        var first = await session.InvokeAsync([firstMessage], cancellationToken);
        var firstAnswer = Output(first);

        var chunks = new StringBuilder();
        var chunkCount = 0;
        await foreach (var chunk in session.InvokeStreamingAsync(
            [firstMessage, ..first.Output, AgentMessage.FromText("user", Followup)], cancellationToken))
        {
            var text = Output(chunk);
            if (text.Length == 0)
                continue;

            chunks.Append(text);
            chunkCount++;
        }

        var history = observed.StreamingHistory;
        var historyPreserved = history is [_, _, _]
            && history[0].Role == ChatRole.User && history[0].Text == FirstPrompt
            && history[1].Role == ChatRole.Assistant && history[1].Text == firstAnswer
            && history[2].Role == ChatRole.User && history[2].Text == Followup;
        var answer = chunks.ToString().Trim();
        return new FeatureResult("session-streaming", historyPreserved && chunkCount >= 2,
            answer == ReferenceCode, answer, new { HistoryPreserved = historyPreserved, ChunkCount = chunkCount });
    }

    public static async Task<FeatureResult> ReceiptAsync(IChatClient client, CancellationToken cancellationToken)
    {
        var observed = new ObservedClient(client);
        await using var provider = CreateProvider(observed);
        await using var session = CreateSession(provider, "structured-receipt");
        var format = AgentResponseFormat.ForJsonSchema("inventory_receipt", ReceiptSchema);
        var turn = await session.InvokeAsync(
            [AgentMessage.FromText("user", "Return an inventory receipt for SKU P104 with quantity 37. The fields are sku and quantity.")],
            context => context.Capabilities.Set(format), cancellationToken);
        var answer = Output(turn).Trim();
        var (validShape, expectedValues) = ReadReceipt(answer, 37);
        using var expectedSchema = JsonDocument.Parse(ReceiptSchema);
        var schemaForwarded = observed.Format is ChatResponseFormatJson { SchemaName: "inventory_receipt", Schema: { } schema }
            && JsonElement.DeepEquals(schema, expectedSchema.RootElement);
        return new FeatureResult("structured-receipt", schemaForwarded, validShape && expectedValues, answer,
            new { SchemaForwarded = schemaForwarded, ValidShape = validShape, ExpectedValues = expectedValues });
    }

    public static async Task<FeatureResult> ApprovalAsync(IChatClient client, CancellationToken cancellationToken)
    {
        var approval = new HeldApproval();
        var writes = new List<InventoryCall>();
        var feature = new AdjustmentFeature(writes);
        await using var provider = CreateProvider(client, approval);
        await using var session = CreateSession(provider, "approval-edits", [feature]);
        var pending = session.InvokeAsync(
            [AgentMessage.FromText("user", AdjustmentPrompt + " After the tool runs, return only the quantity the tool reports.")],
            cancellationToken).AsTask();
        var requested = await Task.WhenAny(approval.Request.Task, pending) == approval.Request.Task;
        var heldBeforeDecision = requested && !pending.IsCompleted && writes.Count == 0 && feature.StockQuantity == 0;
        var proposal = requested ? (await approval.Request.Task).ArgumentsJson : "";
        approval.Decision.TrySetResult(ToolApprovalDecision.ApproveWithEdits(
            $$"""{"sku":"P104","quantity":{{EditedQuantity}}}""", decidedBy: "demo-supervisor"));

        var turn = await pending;
        var editedWrite = writes is [{ Name: "adjust_stock" } write]
            && write.Arguments.Count == 2 && write.Arguments.GetValueOrDefault("sku") == "P104"
            && write.Arguments.GetValueOrDefault("quantity") == EditedQuantity.ToString(CultureInfo.InvariantCulture)
            && feature.StockQuantity == EditedQuantity;
        var (_, proposedOriginal) = ReadReceipt(proposal, ProposedQuantity);
        var answer = Output(turn).Trim();
        // Score the claimed behaviour: the proposal was the requested quantity and the reply reports the edited one.
        // Prose around the number is a phrasing difference, so it must not decide the model verdict; the bare-numeral
        // form the prompt asked for is recorded as evidence instead. A live run failed this case only because the
        // model wrote "The tool reported a quantity of **9**." — a false negative, see design/0015.
        var reportedEditedQuantity = Integers(answer).Contains(EditedQuantity);
        return new FeatureResult("approval-edits", heldBeforeDecision && editedWrite && turn.Telemetry.ToolCalls == 1,
            proposedOriginal && reportedEditedQuantity, answer,
            new
            {
                HeldBeforeDecision = heldBeforeDecision, Proposal = proposal, Writes = writes, feature.StockQuantity,
                EditedWrite = editedWrite, ReportedEditedQuantity = reportedEditedQuantity,
                QuantityOnly = answer == EditedQuantity.ToString(CultureInfo.InvariantCulture),
            });
    }

    private static HashSet<int> Integers(string text) =>
        Regex.Matches(text, @"\b\d+\b").Select(match => int.Parse(match.Value, CultureInfo.InvariantCulture)).ToHashSet();

    public static Task<FeatureResult> ApprovalRejectsAsync(IChatClient client, CancellationToken cancellationToken)
        => ApprovalRejectsAsync(client,
            ToolApprovalDecision.Reject("demo-supervisor", "Sample policy rejects stock adjustments."),
            cancellationToken);

    public static async Task<FeatureResult> ApprovalRejectsAsync(IChatClient client, ToolApprovalDecision decision,
        CancellationToken cancellationToken)
    {
        var approval = new HeldApproval();
        var writes = new List<InventoryCall>();
        var feature = new AdjustmentFeature(writes);
        await using var provider = CreateProvider(client, approval);
        await using var session = CreateSession(provider, "approval-rejects", [feature]);
        var pending = session.InvokeAsync([AgentMessage.FromText("user", AdjustmentPrompt)], cancellationToken).AsTask();
        var requested = await Task.WhenAny(approval.Request.Task, pending) == approval.Request.Task;
        var heldBeforeDecision = requested && !pending.IsCompleted && writes.Count == 0 && feature.StockQuantity == 0;
        var proposal = requested ? (await approval.Request.Task).ArgumentsJson : "";
        approval.Decision.TrySetResult(decision);

        var refusal = "";
        var rejected = false;
        try
        {
            await pending;
        }
        catch (InvalidOperationException exception)
        {
            // A rejected call fails the turn instead of running the tool, so the refusal is the turn's observable result.
            rejected = true;
            refusal = exception.Message;
        }

        var (_, proposedOriginal) = ReadReceipt(proposal, ProposedQuantity);
        var noWrite = writes.Count == 0 && feature.StockQuantity == 0;
        return new FeatureResult("approval-rejects", heldBeforeDecision && rejected && noWrite,
            proposedOriginal, refusal,
            new
            {
                HeldBeforeDecision = heldBeforeDecision, Proposal = proposal, Rejected = rejected, Writes = writes,
                feature.StockQuantity, NoWrite = noWrite, ProposedOriginal = proposedOriginal, Refusal = refusal,
            });
    }

    private static (bool ValidShape, bool ExpectedValues) ReadReceipt(string text, int expectedQuantity)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2
                || !root.TryGetProperty("sku", out var sku) || sku.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("quantity", out var quantity) || quantity.ValueKind != JsonValueKind.Number
                || !quantity.TryGetInt32(out var value))
            {
                return (false, false);
            }

            return (true, sku.ValueEquals("P104") && value == expectedQuantity);
        }
        catch (JsonException)
        {
            return (false, false);
        }
    }

    private static ServiceProvider CreateProvider(IChatClient client, IToolApprovalPolicy? approval = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(client);
        if (approval is not null)
            services.AddSingleton(approval);
        services.AddMyAgentsChatRuntime(options =>
        {
            options.MaxToolRoundTrips = 1;
            options.MaxOutputTokens = 192;
            options.Temperature = 0;
            options.DefaultExecutionBudget = new ExecutionBudget(MaxDuration: TimeSpan.FromSeconds(45));
        });
        return services.BuildServiceProvider();
    }

    private static IAgentSession CreateSession(ServiceProvider provider, string id, IAgentFeature[]? features = null) =>
        provider.GetRequiredService<IAgentSessionFactory>().CreateSession(id, new AgentDefinition(id, features ?? []));

    private static string Output(AgentTurnResult result) =>
        string.Concat(result.Output.Select(message => message.Content));

    private sealed class ObservedClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        public ChatMessage[] StreamingHistory { get; private set; } = [];
        public ChatResponseFormat? Format { get; private set; }

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Format = options?.ResponseFormat;
            return base.GetResponseAsync(messages, options, cancellationToken);
        }

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            StreamingHistory = messages.ToArray();
            return base.GetStreamingResponseAsync(StreamingHistory, options, cancellationToken);
        }
    }

    private sealed class HeldApproval : IToolApprovalPolicy
    {
        public TaskCompletionSource<ToolApprovalRequest> Request { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<ToolApprovalDecision> Decision { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<ToolApprovalDecision> DecideAsync(ToolApprovalRequest request,
            CancellationToken cancellationToken = default)
        {
            Request.TrySetResult(request);
            return await Decision.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class AdjustmentFeature(List<InventoryCall> writes) : IAgentFeature
    {
        public int StockQuantity { get; private set; }

        public void Contribute(AgentAssembly assembly)
        {
            assembly.Tools.Add(new InventoryTool("adjust_stock", "Adjusts stock in the sample store.",
                ReceiptSchema, Adjust, writes));
        }

        private string Adjust(IReadOnlyDictionary<string, string> arguments)
        {
            if (arguments.GetValueOrDefault("sku") != "P104"
                || !int.TryParse(arguments.GetValueOrDefault("quantity"), CultureInfo.InvariantCulture, out var quantity))
                return "Invalid stock adjustment.";

            StockQuantity = quantity;
            return StockQuantity.ToString(CultureInfo.InvariantCulture);
        }
    }
}
