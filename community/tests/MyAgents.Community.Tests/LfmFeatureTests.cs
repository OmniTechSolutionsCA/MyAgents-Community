using LfmInventory;
using Microsoft.Extensions.AI;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

public sealed class LfmFeatureTests
{
    [TestCase("CEDAR-731", true)]
    [TestCase("OAK-112", false)]
    public async Task Streamed_followup_scores_recall_independently_of_stream_transport(string code, bool expected)
    {
        using var client = new ScriptedClient(_ => new ChatMessage(ChatRole.Assistant, "Understood."), code);

        var result = await FeatureChecks.StreamingAsync(client, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.RuntimePassed, Is.True);
            Assert.That(result.ModelPassed, Is.EqualTo(expected));
        });
    }

    [TestCase("""{"sku":"P104","quantity":37}""", true)]
    [TestCase("""{"sku":"P104","quantity":"37"}""", false)]
    [TestCase("""{"sku":"P104","quantity":33}""", false)]
    [TestCase("""{"sku":"P104","quantity":37,"extra":true}""", false)]
    public async Task Receipt_checks_the_provider_format_and_independently_scores_the_json(string json, bool expected)
    {
        using var client = new ScriptedClient(_ => new ChatMessage(ChatRole.Assistant, json));

        var result = await FeatureChecks.ReceiptAsync(client, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.RuntimePassed, Is.True);
            Assert.That(result.ModelPassed, Is.EqualTo(expected));
        });
    }

    [TestCase(12, true)]
    [TestCase(7, false)]
    public async Task Approval_scores_the_model_proposal_separately_from_the_edited_write(int quantity, bool expected)
    {
        var requests = 0;
        using var client = new ScriptedClient(messages =>
        {
            if (++requests == 1)
                return new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("adjust-1", "adjust_stock",
                    new Dictionary<string, object?> { ["sku"] = "P104", ["quantity"] = quantity })]);

            var result = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Single();
            return new ChatMessage(ChatRole.Assistant, result.Result?.ToString());
        });

        var result = await FeatureChecks.ApprovalAsync(client, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.RuntimePassed, Is.True);
            Assert.That(result.ModelPassed, Is.EqualTo(expected));
            Assert.That(result.Answer, Is.EqualTo("9"));
        });
    }

    private sealed class ScriptedClient(
        Func<IEnumerable<ChatMessage>, ChatMessage> respond, string? streamedCode = null) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => Task.FromResult(new ChatResponse(respond(messages)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate(ChatRole.Assistant, streamedCode![..3]);
            yield return new ChatResponseUpdate(ChatRole.Assistant, streamedCode[3..]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
