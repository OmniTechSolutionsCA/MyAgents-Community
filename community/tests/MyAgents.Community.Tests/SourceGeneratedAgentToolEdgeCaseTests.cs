using System.Text.Json;
using MyAgents.Core.Tools;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

public enum SampleShade
{
    Light,
    Dark,
}

public static class EdgeCaseTools
{
    [AgentTool]
    public static string EchoKeyword(string @class) => @class;

    [AgentTool]
    public static int Optional(int? count) => count ?? -1;

    [AgentTool]
    public static string QuoteChar(char mark = '\'') => mark.ToString();

    [AgentTool]
    public static string BackslashChar(char mark = '\\') => mark.ToString();

    [AgentTool]
    public static string NewlineChar(char mark = '\n') => mark.ToString();

#pragma warning disable MYAG002
    [AgentTool]
    public static string Paint(SampleShade shade = SampleShade.Dark) => shade.ToString();
#pragma warning restore MYAG002
}

public static class OverloadedMaths
{
    [AgentTool(Name = "add_ints")]
    public static int Add(int a, int b) => a + b;

    [AgentTool(Name = "add_doubles")]
    public static double Add(double a, double b) => a + b;
}

[TestFixture]
public sealed class SourceGeneratedAgentToolEdgeCaseTests
{
    [Test]
    public async Task Keyword_parameter_is_escaped_in_generated_code_and_keeps_plain_json_name()
    {
        var tool = EdgeCaseToolsAgentToolsExtensions.AsEchoKeywordTool();

        using var doc = JsonDocument.Parse(tool.ParametersSchemaJson!);
        var root = doc.RootElement;
        var props = root.GetProperty("properties");
        Assert.That(props.TryGetProperty("class", out var classProp), Is.True);
        Assert.That(props.TryGetProperty("@class", out _), Is.False);
        Assert.That(classProp.GetProperty("type").GetString(), Is.EqualTo("string"));
        Assert.That(
            root.GetProperty("required").EnumerateArray().Select(e => e.GetString()),
            Is.EquivalentTo(new[] { "class" }));

        var result = await tool.InvokeAsync("""{"class":"hello"}""");
        Assert.That(result, Is.EqualTo("hello"));
    }

    [Test]
    public async Task Enum_default_value_is_emitted_as_a_typed_literal()
    {
        var tool = EdgeCaseToolsAgentToolsExtensions.AsPaintTool();

        var defaultResult = await tool.InvokeAsync("{}");
        Assert.That(defaultResult, Is.EqualTo("Dark"));

        var explicitResult = await tool.InvokeAsync("""{"shade":0}""");
        Assert.That(explicitResult, Is.EqualTo("Light"));
    }

    [Test]
    public void Overloaded_tools_generate_unique_class_and_extension_names()
    {
        var tools = OverloadedMathsAgentToolsExtensions.AsAgentTools();

        Assert.That(tools.Select(t => t.Name), Is.EquivalentTo(new[] { "add_ints", "add_doubles" }));
        Assert.That(
            OverloadedMathsAgentToolsExtensions.AsAddIntsTool().Name,
            Is.EqualTo("add_ints"));
        Assert.That(
            OverloadedMathsAgentToolsExtensions.AsAddDoublesTool().Name,
            Is.EqualTo("add_doubles"));
    }

    [Test]
    public async Task Overloaded_tools_bind_to_their_own_overload()
    {
        var intResult = await OverloadedMathsAgentToolsExtensions
            .AsAddIntsTool()
            .InvokeAsync("""{"a":2,"b":3}""");
        Assert.That(intResult, Is.EqualTo("5"));

        var doubleResult = await OverloadedMathsAgentToolsExtensions
            .AsAddDoublesTool()
            .InvokeAsync("""{"a":1.5,"b":2}""");
        Assert.That(doubleResult, Is.EqualTo("3.5"));
    }

    [Test]
    public async Task Char_default_values_are_emitted_as_valid_escaped_literals()
    {
        Assert.That(
            await EdgeCaseToolsAgentToolsExtensions.AsQuoteCharTool().InvokeAsync("{}"),
            Is.EqualTo("'"));
        Assert.That(
            await EdgeCaseToolsAgentToolsExtensions.AsBackslashCharTool().InvokeAsync("{}"),
            Is.EqualTo("\\"));
        Assert.That(
            await EdgeCaseToolsAgentToolsExtensions.AsNewlineCharTool().InvokeAsync("{}"),
            Is.EqualTo("\n"));
    }

    [Test]
    public async Task Nullable_value_parameter_uses_underlying_schema_type_and_binds_null()
    {
        var tool = EdgeCaseToolsAgentToolsExtensions.AsOptionalTool();

        using var doc = JsonDocument.Parse(tool.ParametersSchemaJson!);
        var root = doc.RootElement;
        var props = root.GetProperty("properties");
        Assert.That(props.TryGetProperty("count", out var countProp), Is.True);
        Assert.That(countProp.GetProperty("type").GetString(), Is.EqualTo("integer"));
        Assert.That(root.TryGetProperty("required", out _), Is.False);

        Assert.That(await tool.InvokeAsync("""{"count":5}"""), Is.EqualTo("5"));
        Assert.That(await tool.InvokeAsync("""{"count":null}"""), Is.EqualTo("-1"));
        Assert.That(await tool.InvokeAsync("{}"), Is.EqualTo("-1"));
    }
}
