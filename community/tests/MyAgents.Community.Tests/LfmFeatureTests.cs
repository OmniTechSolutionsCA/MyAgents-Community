using LfmInventory;
using Microsoft.Extensions.AI;
using MyAgents.Core;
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

    [TestCase(12, "9", true)]
    [TestCase(12, "The tool reported a quantity of **9**.", true)]
    [TestCase(12, "12", false)]
    [TestCase(12, "The stock level is unchanged.", false)]
    [TestCase(7, "7", false)]
    public async Task Approval_scores_the_model_proposal_separately_from_the_edited_write(
        int quantity, string reply, bool expected)
    {
        var requests = 0;
        using var client = new ScriptedClient(messages =>
        {
            if (++requests == 1)
                return new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("adjust-1", "adjust_stock",
                    new Dictionary<string, object?> { ["sku"] = "P104", ["quantity"] = quantity })]);

            // The model's second turn is scored on which quantity it reports, not on how it phrases it.
            Assert.That(messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Single()
                .Result?.ToString(), Is.EqualTo("9"));
            return new ChatMessage(ChatRole.Assistant, reply);
        });

        var result = await FeatureChecks.ApprovalAsync(client, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.RuntimePassed, Is.True);
            Assert.That(result.ModelPassed, Is.EqualTo(expected));
            Assert.That(result.Answer, Is.EqualTo(reply));
        });
    }

    [TestCase(12, true)]
    [TestCase(7, false)]
    public async Task Rejected_approval_commits_no_write_and_scores_the_proposal(int quantity, bool expected)
    {
        using var client = new ScriptedClient(_ => new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent("adjust-1", "adjust_stock",
                new Dictionary<string, object?> { ["sku"] = "P104", ["quantity"] = quantity })]));

        var result = await FeatureChecks.ApprovalRejectsAsync(client, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.RuntimePassed, Is.True);
            Assert.That(result.ModelPassed, Is.EqualTo(expected));
            Assert.That(result.Error, Is.Null);
            Assert.That(result.Answer, Does.Contain("rejected"));
        });
    }

    [Test]
    public async Task Rejected_approval_case_fails_when_the_policy_approves()
    {
        using var client = new ScriptedClient(_ => new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent("adjust-1", "adjust_stock",
                new Dictionary<string, object?> { ["sku"] = "P104", ["quantity"] = 12 })]));

        var result = await FeatureChecks.ApprovalRejectsAsync(client,
            ToolApprovalDecision.Approve("demo-supervisor"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.RuntimePassed, Is.False,
                "A policy that approves must not satisfy a case that asserts no write on rejection.");
            Assert.That(result.ModelPassed, Is.True);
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
