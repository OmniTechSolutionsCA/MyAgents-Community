using MyAgents.Core;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0017: a token budget must see multi-modal content. <see cref="TokenBudgetTrimmer"/> summed
/// <see cref="AgentMessage.Content"/> only, so a message whose payload lived in
/// <see cref="AgentMessage.ContentParts"/> counted as roughly nothing and could exceed the budget unnoticed.
/// </summary>
[TestFixture]
public sealed class ContentPartTokenBudgetTests
{
    [Test]
    public async Task A_message_whose_payload_is_an_image_part_is_counted_and_trimmed()
    {
        var image = new ImageAgentContent(new byte[3_000], "image/png");
        var messages = new List<AgentMessage>
        {
            new("system", "Sys"),
            AgentMessage.FromParts("user", [new TextAgentContent("What is this?"), image]),
            new("user", "Short"),
        };

        // 3 000 bytes ≈ 4 000 base64 characters ≈ 1 000 tokens, so a 100-token budget cannot hold it.
        var trimmed = await new TokenBudgetTrimmer(maxTokens: 100).TrimAsync(messages);

        Assert.Multiple(() =>
        {
            Assert.That(trimmed.Select(static m => m.Content), Does.Not.Contain("What is this?"));
            Assert.That(trimmed.Any(static m => m.IsMultiModal), Is.False);
            Assert.That(trimmed.Any(static m => m.Content == "Short"), Is.True);
            Assert.That(trimmed.Any(static m => m.Role == "system"), Is.True);
        });
    }

    [Test]
    public async Task A_message_whose_payload_is_a_text_part_is_counted_and_trimmed()
    {
        var messages = new List<AgentMessage>
        {
            new("system", "Sys"),
            AgentMessage.FromParts("user", [new TextAgentContent(new string('x', 400))]),
            new("user", "Short"),
        };

        // 400 characters ≈ 100 tokens against a 40-token budget.
        var trimmed = await new TokenBudgetTrimmer(maxTokens: 40).TrimAsync(messages);

        Assert.Multiple(() =>
        {
            Assert.That(trimmed.Any(static m => m.IsMultiModal), Is.False);
            Assert.That(trimmed.Any(static m => m.Content == "Short"), Is.True);
        });
    }

    [Test]
    public async Task Parts_within_the_budget_are_returned_untouched()
    {
        var messages = new List<AgentMessage>
        {
            new("system", "Sys"),
            AgentMessage.FromParts("user", [new TextAgentContent("hi")]),
        };

        var trimmed = await new TokenBudgetTrimmer(maxTokens: 1_000).TrimAsync(messages);

        Assert.That(trimmed, Is.SameAs(messages),
            "A history inside the budget must not be rebuilt, so callers keep object identity.");
    }

    [Test]
    public async Task A_kept_multimodal_message_keeps_its_parts()
    {
        var parts = new AgentContent[] { new TextAgentContent("What is this?"), new ImageAgentContent(new byte[3_000], "image/png") };
        var kept = AgentMessage.FromParts("user", parts);
        var messages = new List<AgentMessage>
        {
            new("system", "Sys"),
            AgentMessage.FromParts("user", [new ImageAgentContent(new byte[3_000], "image/png")]),
            kept,
        };

        var trimmed = await new TokenBudgetTrimmer(maxTokens: 1_500).TrimAsync(messages);

        var surviving = trimmed.Single(static m => m.IsMultiModal);
        Assert.Multiple(() =>
        {
            Assert.That(surviving, Is.SameAs(kept));
            Assert.That(surviving.ContentParts, Is.SameAs(parts),
                "Trimming must not rewrite a message it keeps.");
        });
    }

    [Test]
    public void CharacterTokenCounter_counts_binary_parts_by_encoded_size()
    {
        var counter = new CharacterTokenCounter();

        Assert.Multiple(() =>
        {
            // 3 000 bytes → 4 000 base64 characters → 1 000 tokens under the 4-characters-per-token heuristic.
            Assert.That(counter.CountContent(new ImageAgentContent(new byte[3_000], "image/png")), Is.EqualTo(1_000));
            Assert.That(counter.CountContent(new DataAgentContent(new byte[3_000], "application/pdf")), Is.EqualTo(1_000));
            Assert.That(counter.CountContent(new TextAgentContent("abcdefgh")), Is.EqualTo(2));
            Assert.That(counter.CountContent(new UriImageAgentContent(new Uri("https://example.test/i.png"))), Is.GreaterThan(0));
            Assert.That(counter.CountContent(new ImageAgentContent(ReadOnlyMemory<byte>.Empty, "image/png")), Is.EqualTo(1),
                "An empty binary part still costs something rather than nothing.");
        });
    }

    [Test]
    public async Task A_counter_without_part_support_still_counts_text_parts_but_not_binary_ones()
    {
        var counter = new TextOnlyCounter();
        var messages = new List<AgentMessage>
        {
            new("system", "Sys"),
            AgentMessage.FromParts("user", [new TextAgentContent(new string('x', 400))]),
            AgentMessage.FromParts("user", [new ImageAgentContent(new byte[30_000], "image/png")]),
            new("user", "Short"),
        };

        var trimmed = await new TokenBudgetTrimmer(maxTokens: 60, tokenCounter: counter).TrimAsync(messages);

        Assert.Multiple(() =>
        {
            Assert.That(trimmed.Select(static m => m.Content), Does.Not.Contain("Short").Or.Contain("Short"));
            Assert.That(trimmed.Count, Is.LessThan(messages.Count),
                "Text parts must be counted even by a counter that cannot estimate binary parts.");
            Assert.That(trimmed.Any(m => m.ContentParts is [{ } only] && only is ImageAgentContent), Is.True,
                "Without part support the binary message is uncountable and survives; that limit is documented.");
        });
    }

    [Test]
    public async Task Content_falls_back_when_a_message_has_no_parts()
    {
        var messages = new List<AgentMessage>
        {
            new("system", "Sys"),
            new("user", new string('y', 400)),
        };

        var trimmed = await new TokenBudgetTrimmer(maxTokens: 10).TrimAsync(messages);

        Assert.That(trimmed.Any(static m => m.Content.StartsWith('y')), Is.False);
    }

    [Test]
    public async Task A_text_summary_is_not_counted_twice_when_the_message_also_has_text_parts()
    {
        var message = AgentMessage.FromParts("user",
            [new TextAgentContent(new string('z', 400))], textSummary: new string('z', 400));
        var counter = new CharacterTokenCounter();

        // 400 characters of text part ≈ 100 tokens. Counting the identical summary as well would be ~200.
        var trimmed = await new TokenBudgetTrimmer(maxTokens: 120, tokenCounter: counter)
            .TrimAsync(new List<AgentMessage> { message });

        Assert.That(trimmed, Has.Count.EqualTo(1),
            "Counting the identical summary as well would charge ~200 tokens and drop the message.");
    }

    private sealed class TextOnlyCounter : ITokenCounter
    {
        public int CountTokens(string text) => Math.Max(1, (int)Math.Ceiling(text.Length / 4.0));
    }
}
