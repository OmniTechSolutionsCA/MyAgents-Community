using LfmInventory;
using Microsoft.Extensions.AI;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

public sealed class LfmInventoryTests
{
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
        }), CancellationToken.None);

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
