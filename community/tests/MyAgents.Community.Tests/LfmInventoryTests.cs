using LfmInventory;
using Microsoft.Extensions.AI;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

public sealed class LfmInventoryTests
{
    [TestCase("north", "37", true, true)]
    [TestCase("south", "37", false, true)]
    [TestCase("north", "19", true, false)]
    public async Task Direct_case_scores_the_trace_and_answer_independently(
        string warehouse, string answer, bool tracePassed, bool answerPassed)
    {
        var requests = 0;
        using var client = new ScriptedClient((_, options) =>
        {
            Assert.That(options!.Tools!.OfType<AIFunction>().Select(tool => tool.Name),
                Is.EqualTo(new[] { "get_stock" }));
            return ++requests == 1
                ? Call("stock-1", "get_stock", ("sku", "P104"), ("warehouse", warehouse))
                : new ChatMessage(ChatRole.Assistant, answer);
        });

        var result = await InventorySmoke.RunAsync(client, InventoryCase.Measured[0], CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.TracePassed, Is.EqualTo(tracePassed));
            Assert.That(result.AnswerPassed, Is.EqualTo(answerPassed));
            Assert.That(result.Passed, Is.EqualTo(tracePassed && answerPassed));
        });
    }

    [Test]
    public async Task Dependent_lookup_uses_the_sku_returned_by_the_first_tool()
    {
        var requests = 0;
        var observedSku = false;
        using var client = new ScriptedClient((messages, _) =>
        {
            switch (++requests)
            {
                case 1:
                    return Call("sku-1", "find_sku", ("product_name", "Desk Lamp"));
                case 2:
                    observedSku = messages.SelectMany(message => message.Contents)
                        .OfType<FunctionResultContent>().Any(result => result.CallId == "sku-1"
                            && result.Result?.ToString() == "P104");
                    return Call("stock-1", "get_stock", ("sku", "P104"), ("warehouse", "north"));
                default:
                    return new ChatMessage(ChatRole.Assistant, "37");
            }
        });

        var result = await InventorySmoke.RunAsync(client, InventoryCase.Measured[4], CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(observedSku, Is.True);
            Assert.That(result.Passed, Is.True);
            Assert.That(result.ModelRequests, Is.EqualTo(3));
        });
    }

    [TestCase(7, "Which warehouse should I check?")]
    [TestCase(8, "Which product or SKU should I check?")]
    [TestCase(9, "Which warehouse should I check?")]
    public async Task Missing_input_is_clarified_without_contacting_the_model(int index, string expected)
    {
        using var client = new ScriptedClient((_, _) =>
            throw new AssertionException("Incomplete input should never reach the model."));

        var result = await InventorySmoke.RunAsync(client, InventoryCase.Measured[index], CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True);
            Assert.That(result.Answer, Is.EqualTo(expected));
            Assert.That(result.TracePassed, Is.True);
            Assert.That(result.ToolCalls, Is.Zero);
            Assert.That(result.ModelRequests, Is.Zero);
        });
    }

    private static ChatMessage Call(string id, string name, params (string Key, string Value)[] arguments) =>
        new(ChatRole.Assistant, [new FunctionCallContent(id, name,
            arguments.ToDictionary(argument => argument.Key, argument => (object?)argument.Value))]);

    [TestCase("37", true)]
    [TestCase("12", false)]
    public async Task Smoke_checks_the_tool_arguments_and_final_quantity(string answer, bool expected)
    {
        var calls = 0;
        var observedToolResult = false;
        var result = await InventorySmoke.RunAsync(new ScriptedClient((messages, _) =>
        {
            if (++calls == 1)
            {
                return new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("stock-1", "get_stock",
                        new Dictionary<string, object?> { ["sku"] = "P104", ["warehouse"] = "north" })]);
            }

            observedToolResult = messages.SelectMany(message => message.Contents)
                .OfType<FunctionResultContent>().Any(result => result.CallId == "stock-1"
                    && result.Result?.ToString() == "37");
            return new ChatMessage(ChatRole.Assistant, answer);
        }), InventoryCase.Measured[0], CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(observedToolResult, Is.True);
            Assert.That(result.Passed, Is.EqualTo(expected));
            Assert.That(result.ModelRequests, Is.EqualTo(2));
        });
    }

    private sealed class ScriptedClient(
        Func<IEnumerable<ChatMessage>, ChatOptions?, ChatMessage> respond) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(respond(messages, options)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
