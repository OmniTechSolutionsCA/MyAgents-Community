using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using MyAgents.Agents;
using MyAgents.Core;

namespace MyAgents.Tests;

/// <summary>
/// Multi-step, tool-driven coding tasks against a real workspace on disk.
/// Each test checks the files the agent left behind, not only its reply text.
/// </summary>
[TestFixture]
[Category("Integration")]
[Category("LiveModel")]
[CancelAfter(300_000)]
public sealed class MultiStepCodingIntegrationTests
{
    private IChatClient _chat = null!;
    private string _workspace = null!;
    private List<string> _log = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _chat = AgentTestKit.CreateChatClient();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        (_chat as IDisposable)?.Dispose();
    }

    [SetUp]
    public void SetUp()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "myagents-ws-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspace);
        _log = [];
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_workspace))
            Directory.Delete(_workspace, recursive: true);
    }

    private string Resolve(string path) => Path.Combine(_workspace, path);

    /// <summary>File tools over the per-test workspace. Every call is logged in order.</summary>
    private ToolsFeature WorkspaceTools()
    {
        var tools = new ToolsFeature();

        Func<string> listFiles = ListFiles;
        Func<string, string> readFile = ReadFile;
        Func<string, string, string> writeFile = WriteFile;
        Func<string, string, string, string> replaceInFile = ReplaceInFile;

        tools.AddFunction(listFiles, "list_files", "Lists the file names in the workspace.", JsonSerializerOptions.Default);
        tools.AddFunction(readFile, "read_file", "Reads a text file from the workspace.", JsonSerializerOptions.Default);
        tools.AddFunction(writeFile, "write_file", "Writes text to a file in the workspace, replacing its contents.", JsonSerializerOptions.Default);
        tools.AddFunction(replaceInFile, "replace_in_file", "Replaces one exact piece of text in a workspace file with new text.", JsonSerializerOptions.Default);
        return tools;

        string ListFiles()
        {
            _log.Add("list_files");
            return string.Join("\n", Directory.GetFiles(_workspace).Select(Path.GetFileName));
        }

        string ReadFile(string path)
        {
            _log.Add($"read_file:{path}");
            var full = Resolve(path);
            return File.Exists(full) ? File.ReadAllText(full) : $"Error: file '{path}' was not found.";
        }

        string WriteFile(string path, string content)
        {
            _log.Add($"write_file:{path}");
            File.WriteAllText(Resolve(path), content);
            return $"Wrote {content.Length} characters to {path}.";
        }

        string ReplaceInFile(string path, string oldText, string newText)
        {
            _log.Add($"replace_in_file:{path}");
            var full = Resolve(path);
            if (!File.Exists(full))
                return $"Error: file '{path}' was not found.";
            var text = File.ReadAllText(full);
            if (!text.Contains(oldText, StringComparison.Ordinal))
                return "Error: the text to replace was not found.";
            File.WriteAllText(full, text.Replace(oldText, newText, StringComparison.Ordinal));
            return $"Replaced the text in {path}.";
        }
    }

    private static string AssistantText(AgentTurnResult result) => AgentTestKit.AssistantText(result);

    [Test]
    public async Task Coding_SumsNumbersFromOneFileIntoAnother()
    {
        File.WriteAllText(Resolve("numbers.txt"), "4\n9\n12\n");
        var session = AgentTestKit.CreateSession(_chat, "sum-1", [WorkspaceTools()]);

        await session.InvokeAsync(
            AgentTestKit.UserMessage(
                "Read numbers.txt, add up all the numbers in it, and write the total into total.txt. " +
                "Use the tools to do this."),
            TestContext.CurrentContext.CancellationToken);

        TestContext.Out.WriteLine($"Calls: {string.Join(", ", _log)}");
        Assert.That(File.Exists(Resolve("total.txt")), Is.True, "total.txt was not written.");
        Assert.That(File.ReadAllText(Resolve("total.txt")).Trim(), Is.EqualTo("25"));

        var readIndex = _log.FindIndex(c => c == "read_file:numbers.txt");
        var writeIndex = _log.FindIndex(c => c == "write_file:total.txt");
        Assert.That(readIndex, Is.GreaterThanOrEqualTo(0), "numbers.txt was never read.");
        Assert.That(writeIndex, Is.GreaterThan(readIndex), "The total was written before the numbers were read.");
    }

    [Test]
    public async Task Coding_ChainsTwoLookupToolsIntoAComputedAnswer()
    {
        // Normalise the item name (case and a trailing plural 's') so the lookup matches "apple" and "apples".
        static string Normalise(string item) => item.Trim().ToLowerInvariant().TrimEnd('s');
        Func<string, string> unitPrice = item => Normalise(item) == "apple" ? "4" : "unknown";
        Func<string, string> orderQuantity = item => Normalise(item) == "apple" ? "7" : "unknown";
        var pricing = new ToolsFeature();
        pricing.AddFunction(unitPrice, "get_unit_price", "Gets the unit price of an item in dollars.", JsonSerializerOptions.Default);
        pricing.AddFunction(orderQuantity, "get_order_quantity", "Gets the quantity ordered for an item.", JsonSerializerOptions.Default);

        var session = AgentTestKit.CreateSession(_chat, "chain-1", [pricing]);

        var result = await session.InvokeAsync(
            AgentTestKit.UserMessage(
                "What is the total cost of the apples in my order? Look up the unit price and the " +
                "ordered quantity with the tools, then multiply them and give the total in dollars."),
            TestContext.CurrentContext.CancellationToken);

        TestContext.Out.WriteLine($"Reply: {AssistantText(result)}");
        Assert.That(AssistantText(result), Does.Contain("28"));
    }

    [Test]
    public async Task Coding_RecoversFromAMissingFileNameByListingFirst()
    {
        File.WriteAllText(Resolve("report_2026.txt"), "status: ok");
        var session = AgentTestKit.CreateSession(_chat, "recover-1", [WorkspaceTools()]);

        var result = await session.InvokeAsync(
            AgentTestKit.UserMessage("Read the report in the workspace and tell me its status."),
            TestContext.CurrentContext.CancellationToken);

        TestContext.Out.WriteLine($"Calls: {string.Join(", ", _log)}");
        TestContext.Out.WriteLine($"Reply: {AssistantText(result)}");
        Assert.That(_log, Does.Contain("read_file:report_2026.txt"), "The report was never read.");
        Assert.That(AssistantText(result), Does.Contain("ok").IgnoreCase);
    }

    [Test]
    public async Task Coding_StopsAtTheToolRoundLimit()
    {
        File.WriteAllText(Resolve("numbers.txt"), "4\n9\n12\n");
        var session = AgentTestKit.CreateSession(
            _chat,
            "limit-1",
            [WorkspaceTools()],
            maxToolRoundTrips: 1);

        // Rounds are numbered from 0, so a limit of 1 lets round 0 run its tools. The runtime throws when the
        // model asks for tools again in round 1, before those tools run. The throw therefore proves that the
        // model requested tools in round 0 and again in round 1.
        var limit = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.InvokeAsync(
                AgentTestKit.UserMessage(
                    "Read numbers.txt, add up all the numbers in it, and write the total into total.txt. " +
                    "Use the tools to do this."),
                TestContext.CurrentContext.CancellationToken).AsTask());

        TestContext.Out.WriteLine($"Calls: {string.Join(", ", _log)}");
        TestContext.Out.WriteLine($"Turn threw: {limit!.GetType().FullName}: {limit.Message}");

        Assert.That(limit!.Message, Does.Contain("tool round-trip limit of 1"));
        Assert.That(_log, Is.Not.Empty, "No tool ran in the allowed round, so the model never requested one.");
        Assert.That(File.Exists(Resolve("total.txt")), Is.False,
            "total.txt was written even though the tool round limit was 1.");
    }

    [Test]
    public async Task Coding_EditsASourceFileWithAReplaceTool()
    {
        File.WriteAllText(
            Resolve("Calculator.cs"),
            "public static class Calculator\n{\n    public static int Add(int a, int b) => a + b;\n}\n");
        var session = AgentTestKit.CreateSession(_chat, "edit-1", [WorkspaceTools()]);

        await session.InvokeAsync(
            AgentTestKit.UserMessage(
                "Read Calculator.cs, then change the Add method so it returns a * b instead of a + b. " +
                "Use the replace_in_file tool to make the change."),
            TestContext.CurrentContext.CancellationToken);

        var source = File.ReadAllText(Resolve("Calculator.cs"));
        TestContext.Out.WriteLine($"Calls: {string.Join(", ", _log)}");
        TestContext.Out.WriteLine($"Calculator.cs after the turn:\n{source}");

        // Observed failure: in one full-suite run the model's replace_in_file call left the body as "=> * b;".
        // The tool wrote exactly what the model asked for, so the damage came from the model's text, not the file
        // handling. The checks below require the whole method to be exactly right, so a damaged body fails with the
        // file contents in the message.
        Assert.That(Regex.IsMatch(source, @"public static int Add\(int a, int b\) => a \* b;"), Is.True,
            $"Add does not return exactly 'a * b'. File after the turn:\n{source}");
        Assert.That(source, Does.Contain("public static class Calculator"), "The class declaration was damaged.");
        Assert.That(Regex.Matches(source, @"\bAdd\(").Count, Is.EqualTo(1), "The Add method was duplicated or removed.");
    }
}
