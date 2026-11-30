using System.Text.Json;
using MyAgents.Core;
using MyAgents.Core.Tools;
using MyAgents.Mcp;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class ToolResilienceTests
{
    [Test]
    public void DelegateTool_throws_when_arguments_are_not_valid_json()
    {
        var tool = DelegateTool.Create((string text) => text, name: "echo");

        var exception = Assert.ThrowsAsync<JsonException>(async () =>
            await tool.InvokeAsync("{ not json ]"));

        Assert.That(exception!.Message, Does.Contain("echo"));
    }

    [Test]
    public async Task DelegateTool_treats_blank_arguments_as_no_arguments()
    {
        var tool = DelegateTool.Create((string text = "default") => text, name: "echo");

        Assert.That(await tool.InvokeAsync("   "), Is.EqualTo("default"));
    }

    [Test]
    public void DynamicToolCatalog_throws_when_a_source_declares_duplicate_tool_names()
    {
        var catalog = new DynamicToolCatalog();

        var exception = Assert.Throws<ArgumentException>(() =>
            catalog.SetDynamicTools("server", [new NamedTool("dup"), new NamedTool("dup")]));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Message, Does.Contain("dup"));
            Assert.That(catalog.Tools, Is.Empty);
        });
    }

    [Test]
    public void ResilientTool_forwards_metadata_from_the_inner_tool()
    {
        var inner = new NamedTool("search");
        var tool = new ResilientTool(inner);

        Assert.Multiple(() =>
        {
            Assert.That(tool.Name, Is.EqualTo("search"));
            Assert.That(tool.Description, Is.EqualTo("Tool search"));
            Assert.That(tool.ParametersSchemaJson, Is.EqualTo("""{"type":"object"}"""));
        });
    }

    [Test]
    public void ResilientTool_rejects_invalid_configuration()
    {
        var inner = new NamedTool("search");

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentNullException>(() => new ResilientTool(null!));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ResilientTool(inner, maxAttempts: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ResilientTool(inner, timeout: TimeSpan.Zero));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ResilientTool(inner, retryDelay: TimeSpan.FromSeconds(-1)));
        });
    }

    [Test]
    public void ResilientTool_throws_a_timeout_when_the_tool_exceeds_the_timeout()
    {
        var tool = new ResilientTool(new SlowTool(), timeout: TimeSpan.FromMilliseconds(20));

        var exception = Assert.ThrowsAsync<TimeoutException>(async () => await tool.InvokeAsync("{}"));

        Assert.That(exception!.Message, Does.Contain("slow"));
    }

    [Test]
    public async Task ResilientTool_retries_until_the_tool_succeeds()
    {
        var inner = new FlakyTool(failuresBeforeSuccess: 2);
        var tool = new ResilientTool(inner, maxAttempts: 3);

        var result = await tool.InvokeAsync("{}");

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo("ok"));
            Assert.That(inner.Attempts, Is.EqualTo(3));
        });
    }

    [Test]
    public void ResilientTool_stops_retrying_once_attempts_are_exhausted()
    {
        var inner = new FlakyTool(failuresBeforeSuccess: 5);
        var tool = new ResilientTool(inner, maxAttempts: 2);

        Assert.ThrowsAsync<InvalidOperationException>(async () => await tool.InvokeAsync("{}"));
        Assert.That(inner.Attempts, Is.EqualTo(2));
    }

    [Test]
    public void ResilientTool_does_not_retry_when_the_caller_cancels()
    {
        var inner = new FlakyTool(failuresBeforeSuccess: 5);
        var tool = new ResilientTool(inner, maxAttempts: 3);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await tool.InvokeAsync("{}", cancellation.Token));
        Assert.That(inner.Attempts, Is.EqualTo(1));
    }

    [Test]
    public async Task ResilientTool_preserves_rich_content_from_a_content_tool()
    {
        var tool = new ResilientTool(new ContentTool());

        var parts = await tool.InvokeContentAsync("{}");

        Assert.Multiple(() =>
        {
            Assert.That(parts, Has.Count.EqualTo(2));
            Assert.That(parts[0], Is.InstanceOf<TextAgentContent>());
            Assert.That(parts[1], Is.InstanceOf<ImageAgentContent>());
        });
    }

    [Test]
    public async Task ResilientTool_wraps_a_plain_tool_result_as_text_content()
    {
        var tool = new ResilientTool(new NamedTool("search"));

        var parts = await tool.InvokeContentAsync("{}");

        Assert.Multiple(() =>
        {
            Assert.That(parts, Has.Count.EqualTo(1));
            Assert.That(((TextAgentContent)parts[0]).Text, Is.EqualTo("result-from-search"));
        });
    }

    [Test]
    public async Task ResilientTool_text_projection_matches_the_inner_tool()
    {
        var tool = new ResilientTool(new NamedTool("search"));

        Assert.That(await tool.InvokeAsync("{}"), Is.EqualTo("result-from-search"));
    }

    private sealed class NamedTool(string name) : ITool
    {
        public string Name => name;
        public string? Description => $"Tool {name}";
        public string? ParametersSchemaJson => """{"type":"object"}""";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
            => ValueTask.FromResult($"result-from-{name}");
    }

    private sealed class SlowTool : ITool
    {
        public string Name => "slow";
        public string? Description => "Takes too long.";

        public async ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return "never";
        }
    }

    private sealed class FlakyTool(int failuresBeforeSuccess) : ITool
    {
        public int Attempts { get; private set; }

        public string Name => "flaky";
        public string? Description => "Fails a few times before succeeding.";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
        {
            Attempts++;
            cancellationToken.ThrowIfCancellationRequested();
            return Attempts <= failuresBeforeSuccess
                ? throw new InvalidOperationException("transient failure")
                : ValueTask.FromResult("ok");
        }
    }

    private sealed class ContentTool : IContentTool
    {
        public string Name => "content";
        public string? Description => "Returns text and an image.";

        public ValueTask<string> InvokeAsync(string jsonArguments, CancellationToken cancellationToken = default)
            => ValueTask.FromResult("caption");

        public ValueTask<IReadOnlyList<AgentContent>> InvokeContentAsync(
            string jsonArguments,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentContent>>(
                [new TextAgentContent("caption"), new ImageAgentContent(new byte[] { 1, 2, 3 }, "image/png")]);
    }
}
