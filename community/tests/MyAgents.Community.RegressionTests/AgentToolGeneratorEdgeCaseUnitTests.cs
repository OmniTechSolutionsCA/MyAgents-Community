using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using MyAgents.Core.Tools;

namespace MyAgents.Tests;

/// <summary>
/// Edge cases for the published MyAgents.Generators analyzer: return-value formatting, less common parameter types,
/// argument binding failures, default values, escaping, mixed static and instance tools, and source shapes the
/// generator must either handle or diagnose. The analyzer is loaded from the NuGet package folder and run through
/// Roslyn; emitted tools are invoked through <see cref="ITool"/>.
/// </summary>
[TestFixture]
[Category("Unit")]
public sealed class AgentToolGeneratorEdgeCaseUnitTests
{
    private const string Header = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using MyAgents.Core.Tools;

        namespace Sample.Edge;

        """;

    private const string EdgeSource = """
        public enum Shade { Light, Dark }

        public sealed class Kinds
        {
            [AgentTool(Description = "Halves a number.")]
            public static double Half(double value) => value / 2;

            [AgentTool]
            public static decimal Price(decimal amount) => amount;

            [AgentTool]
            public static long Big(long value) => value;

            [AgentTool]
            public static bool Not(bool flag) => !flag;

            [AgentTool]
            public static void Nothing(string text) { }

            [AgentTool]
            public static Task DoAsync(string text) => Task.CompletedTask;

            [AgentTool]
            public static ValueTask<int> CountAsync(string text) => new(text.Length);

            [AgentTool]
            public static string? Maybe(bool give) => give ? "x" : null;

            [AgentTool]
            public static string Note(string? note) => note ?? "<none>";

            [AgentTool]
            public static int Small(short s, byte b) => s + b;

            [AgentTool]
            public static string When(DateTime at) => at.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

            [AgentTool]
            public static string Letter(char c) => c.ToString();

            [AgentTool]
            public static string Described([System.ComponentModel.Description("The city name.")] string city) => city;

            [AgentTool]
            public static int Optional(int? count) => count ?? -1;

            [AgentTool]
            public static string Paint(Shade shade) => shade.ToString();

            [AgentTool]
            public static int[] Range(int n)
            {
                var values = new int[n];
                for (var i = 0; i < n; i++) values[i] = i;
                return values;
            }

            [AgentTool]
            public static string Defaults(long l = -5, double d = 2.5, bool b = true, string s = "a \"q\" \\ b\nc") =>
                l.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" +
                d.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + b + "|" + s;

            [AgentTool(Name = "say \"hi\"", Description = "Line one.\nSays \"hi\" \\ back.")]
            public static string Odd() => "hi";
        }

        public sealed class Mixed
        {
            public string Prefix { get; set; } = ">";

            [AgentTool]
            public string Tag(string text) => Prefix + text;

            [AgentTool]
            public static string Plain(string text) => text;
        }

        """;

    private static readonly Lazy<IIncrementalGenerator> Generator = new(() =>
    {
        var path = Metadata("MyAgentsGeneratorPath");
        Assert.That(File.Exists(path), Is.True, $"Published analyzer not found at '{path}'.");
        var type = Assembly.LoadFrom(path).GetType("MyAgents.Generators.AgentToolGenerator", throwOnError: true)!;
        return (IIncrementalGenerator)Activator.CreateInstance(type)!;
    });

    private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(() =>
    {
        var builder = ImmutableArray.CreateBuilder<MetadataReference>();
        var trusted = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? string.Empty;
        foreach (var path in trusted.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            builder.Add(MetadataReference.CreateFromFile(path));
        builder.Add(MetadataReference.CreateFromFile(typeof(AgentToolAttribute).Assembly.Location));
        return builder.ToImmutable();
    });

    private static readonly Lazy<Run> Edge = new(() => Generate(Header + EdgeSource));

    private static readonly Lazy<Assembly> EdgeAssembly = new(() =>
    {
        var run = Edge.Value;
        Assert.That(run.CompileErrors, Is.Empty, "Generated code for the edge sample must compile: " + string.Join("; ", run.CompileErrors));
        return Emit(run.Compilation);
    });

    private static string Metadata(string key) =>
        typeof(AgentToolGeneratorEdgeCaseUnitTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == key)
            .Value!;

    private sealed record Run(
        ImmutableArray<Diagnostic> GeneratorDiagnostics,
        ImmutableArray<Diagnostic> CompileErrors,
        Compilation Compilation);

    private static Run Generate(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest), path: "Edge.cs");
        var compilation = CSharpCompilation.Create(
            "Edge" + Guid.NewGuid().ToString("N"),
            [tree],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(Generator.Value.AsSourceGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var generatorDiagnostics);
        var errors = updated.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        foreach (var error in errors)
            TestContext.Out.WriteLine($"Compile error: {error}");
        return new Run(generatorDiagnostics, errors, updated);
    }

    private static Assembly Emit(Compilation compilation)
    {
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        if (!emit.Success)
            Assert.Fail("Emit failed: " + string.Join("; ", emit.Diagnostics.Select(d => d.ToString())));
        return Assembly.Load(stream.ToArray());
    }

    private static Type Extensions(string owner) =>
        EdgeAssembly.Value.GetType($"Sample.Edge.{owner}AgentToolsExtensions")
        ?? throw new InvalidOperationException($"Extensions class for '{owner}' was not generated.");

    private static ITool Tool(string methodName) =>
        (ITool)Extensions("Kinds").GetMethod("As" + methodName + "Tool")!.Invoke(null, null)!;

    private static JsonElement Property(ITool tool, string name) =>
        JsonDocument.Parse(tool.ParametersSchemaJson!).RootElement.GetProperty("properties").GetProperty(name).Clone();

    private static List<string> Required(ITool tool) =>
        JsonDocument.Parse(tool.ParametersSchemaJson!).RootElement.TryGetProperty("required", out var required)
            ? required.EnumerateArray().Select(e => e.GetString()!).ToList()
            : [];

    private static Task<string> Call(string methodName, string json) => Tool(methodName).InvokeAsync(json).AsTask();

    // ---------------------------------------------------------------- return values

    [Test]
    public async Task DoubleResult_IsFormattedWithTheInvariantCulture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.That(await Call("Half", "{\"value\":3}"), Is.EqualTo("1.5"));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Test]
    public async Task DecimalAndLongResults_KeepFullPrecision()
    {
        Assert.That(await Call("Price", "{\"amount\":19.99}"), Is.EqualTo("19.99"));
        Assert.That(await Call("Big", "{\"value\":9007199254740993}"), Is.EqualTo("9007199254740993"));
    }

    [Test]
    public async Task BoolVoidTaskAndNullResults_UseTheDocumentedStrings()
    {
        Assert.That(await Call("Not", "{\"flag\":true}"), Is.EqualTo("false"));
        Assert.That(await Call("Nothing", "{\"text\":\"x\"}"), Is.EqualTo("null"));
        Assert.That(await Call("DoAsync", "{\"text\":\"x\"}"), Is.EqualTo("true"));
        Assert.That(await Call("CountAsync", "{\"text\":\"hello\"}"), Is.EqualTo("5"));
        Assert.That(await Call("Maybe", "{\"give\":false}"), Is.EqualTo("null"));
    }

    [Test]
    public async Task ArrayResult_IsSerializedAsJson()
    {
        Assert.That(await Call("Range", "{\"n\":3}"), Is.EqualTo("[0,1,2]"));
    }

    // ---------------------------------------------------------------- parameter types

    [Test]
    public async Task NullableReferenceParameter_IsOptional_AndAcceptsAbsentOrNull()
    {
        var note = Tool("Note");

        Assert.That(Required(note), Is.Empty);
        Assert.That(await Call("Note", "{}"), Is.EqualTo("<none>"));
        Assert.That(await Call("Note", "{\"note\":null}"), Is.EqualTo("<none>"));
        Assert.That(await Call("Note", "{\"note\":\"hi\"}"), Is.EqualTo("hi"));
    }

    [Test]
    public async Task ShortAndByteParameters_AreIntegersInTheSchema_AndBind()
    {
        var small = Tool("Small");

        Assert.That(Property(small, "s").GetProperty("type").GetString(), Is.EqualTo("integer"));
        Assert.That(Property(small, "b").GetProperty("type").GetString(), Is.EqualTo("integer"));
        Assert.That(await Call("Small", "{\"s\":-3,\"b\":250}"), Is.EqualTo("247"));
        await Assert.CatchAsync<JsonException>(async () => await Call("Small", "{\"s\":1,\"b\":300}"));
    }

    [Test]
    public async Task DateTimeAndCharParameters_AreStringsInTheSchema_AndBind()
    {
        Assert.That(Property(Tool("When"), "at").GetProperty("type").GetString(), Is.EqualTo("string"));
        Assert.That(Property(Tool("Letter"), "c").GetProperty("type").GetString(), Is.EqualTo("string"));
        Assert.That(await Call("When", "{\"at\":\"2026-12-16T10:00:00Z\"}"), Is.EqualTo("2026-12-16"));
        Assert.That(await Call("Letter", "{\"c\":\"x\"}"), Is.EqualTo("x"));
    }

    [Test]
    public void ParameterDescriptionAttribute_AppearsInTheSchema()
    {
        Assert.That(Property(Tool("Described"), "city").GetProperty("description").GetString(), Is.EqualTo("The city name."));
    }

    [Test]
    public async Task NullableIntParameter_IsOptional_AndBinds()
    {
        var optional = Tool("Optional");

        Assert.That(Required(optional), Is.Empty);
        Assert.That(await Call("Optional", "{}"), Is.EqualTo("-1"));
        Assert.That(await Call("Optional", "{\"count\":7}"), Is.EqualTo("7"));
    }

    [Test]
    public void NullableIntParameter_IsAnIntegerInTheSchema()
    {
        var type = Property(Tool("Optional"), "count").GetProperty("type").GetString();

        Assert.That(type, Is.EqualTo("integer"), "An int? parameter was advertised to the model as a JSON object.");
    }

    [Test]
    public async Task EnumParameter_BindsFromItsNumericValue()
    {
        Assert.That(await Call("Paint", "{\"shade\":1}"), Is.EqualTo("Dark"));
    }

    // ---------------------------------------------------------------- argument binding

    [Test]
    public async Task ArgumentNames_MatchIgnoringCase()
    {
        Assert.That(await Call("Half", "{\"VALUE\":5}"), Is.EqualTo("2.5"));
    }

    [Test]
    public async Task UnknownArguments_AreIgnored()
    {
        Assert.That(await Call("Half", "{\"value\":4,\"extra\":\"x\",\"more\":[1]}"), Is.EqualTo("2"));
    }

    [TestCase("Half", "{\"value\":null}", TestName = "NullForARequiredDouble_IsAJsonError")]
    [TestCase("Big", "{\"value\":1.5}", TestName = "FractionForALong_IsAJsonError")]
    [TestCase("Small", "{\"s\":40000,\"b\":1}", TestName = "OverflowForAShort_IsAJsonError")]
    [TestCase("Not", "{\"flag\":\"true\"}", TestName = "StringForABool_IsAJsonError")]
    [TestCase("Letter", "{\"c\":5}", TestName = "NumberForAChar_IsAJsonError")]
    [TestCase("Note", "{\"note\":42}", TestName = "NumberForAString_IsAJsonError")]
    public async Task WronglyTypedArgument_IsAJsonException(string method, string json)
    {
        await Assert.CatchAsync<JsonException>(async () => await Call(method, json));
    }

    [Test]
    public async Task WronglyTypedArgument_ErrorNamesTheArgumentAndTheTool()
    {
        var ex = await Assert.CatchAsync<JsonException>(async () => await Call("CountAsync", "{\"text\":5}"));

        Assert.That(ex!.Message, Does.Contain("'text'").And.Contain("CountAsync"));
    }

    [Test]
    public async Task ArgumentsThatAreNotAnObject_AreTreatedAsMissing()
    {
        var ex = await Assert.CatchAsync<ArgumentException>(async () => await Call("Half", "[3]"));

        Assert.That(ex!.Message, Does.Contain("Missing required argument 'value'"));
    }

    // ---------------------------------------------------------------- defaults and escaping

    [Test]
    public async Task DefaultValues_OfEveryPrimitiveKind_AreUsed_WhenArgumentsAreAbsent()
    {
        var defaults = Tool("Defaults");

        Assert.That(Required(defaults), Is.Empty);
        Assert.That(await Call("Defaults", "{}"), Is.EqualTo("-5|2.5|True|a \"q\" \\ b\nc"));
        Assert.That(await Call("Defaults", "{\"l\":1,\"b\":false}"), Is.EqualTo("1|2.5|False|a \"q\" \\ b\nc"));
    }

    [Test]
    public void ToolNameAndDescription_WithQuotesBackslashesAndNewlines_RoundTrip()
    {
        var odd = Tool("Odd");

        Assert.That(odd.Name, Is.EqualTo("say \"hi\""));
        Assert.That(odd.Description, Is.EqualTo("Line one.\nSays \"hi\" \\ back."));
        Assert.That(() => JsonDocument.Parse(odd.ParametersSchemaJson!), Throws.Nothing);
    }

    [Test]
    public void ToolWithoutADescription_HasANullDescription()
    {
        Assert.That(Tool("Big").Description, Is.Null);
    }

    // ---------------------------------------------------------------- mixed static and instance tools

    [Test]
    public async Task MixedType_AsAgentTools_BindsTheInstanceTool_AndIncludesTheStaticOne()
    {
        var mixedType = EdgeAssembly.Value.GetType("Sample.Edge.Mixed")!;
        var instance = Activator.CreateInstance(mixedType)!;
        mixedType.GetProperty("Prefix")!.SetValue(instance, "#");

        var tools = (IReadOnlyList<ITool>)Extensions("Mixed").GetMethod("AsAgentTools")!.Invoke(null, [instance])!;

        Assert.That(tools.Select(t => t.Name), Is.EquivalentTo(new[] { "Tag", "Plain" }));
        Assert.That(await tools.Single(t => t.Name == "Tag").InvokeAsync("{\"text\":\"x\"}"), Is.EqualTo("#x"));
        Assert.That(await tools.Single(t => t.Name == "Plain").InvokeAsync("{\"text\":\"x\"}"), Is.EqualTo("x"));
    }

    // ---------------------------------------------------------------- source shapes that must compile or be diagnosed

    /// <summary>True when the run either compiled cleanly or the generator explained why with a MYAG diagnostic.</summary>
    private static void AssertCompilesOrIsDiagnosed(Run run, string because)
    {
        var mine = run.GeneratorDiagnostics.Where(d => d.Id.StartsWith("MYAG", StringComparison.Ordinal)).ToList();
        foreach (var d in mine)
            TestContext.Out.WriteLine($"Generator diagnostic: {d}");
        Assert.That(run.CompileErrors.IsEmpty || mine.Any(d => d.Severity == DiagnosticSeverity.Error), Is.True, because);
    }

    [Test]
    public async Task ParameterNamedWithAKeyword_Compiles_AndBindsByItsPlainName()
    {
        var run = Generate(Header + """
            public sealed class Words
            {
                [AgentTool]
                public static string Echo(string @class) => @class;
            }
            """);

        Assert.That(run.CompileErrors, Is.Empty, "A parameter named @class produced generated code that does not compile.");
        var tool = (ITool)Emit(run.Compilation).GetType("Sample.Edge.WordsAgentToolsExtensions")!
            .GetMethod("AsEchoTool")!.Invoke(null, null)!;
        Assert.That(await tool.InvokeAsync("{\"class\":\"x\"}"), Is.EqualTo("x"));
    }

    [Test]
    public void EnumParameterWithANonZeroDefault_Compiles()
    {
        var run = Generate(Header + """
            public enum Shade { Light, Dark }

            public sealed class Painter
            {
                [AgentTool]
                public static string Paint(Shade shade = Shade.Dark) => shade.ToString();
            }
            """);

        Assert.That(run.CompileErrors, Is.Empty, "An enum default value produced generated code that does not compile.");
    }

    [Test]
    public void CharParameterWithAQuoteDefault_Compiles()
    {
        var run = Generate(Header + """
            public sealed class Quoter
            {
                [AgentTool]
                public static string Quote(char mark = '\'') => mark.ToString();
            }
            """);

        Assert.That(run.CompileErrors, Is.Empty, "A char default of '\\'' produced generated code that does not compile.");
    }

    [Test]
    public void OverloadedToolMethods_WithDistinctToolNames_Compile()
    {
        var run = Generate(Header + """
            public sealed class Maths
            {
                [AgentTool(Name = "add_ints")]
                public static int Add(int a, int b) => a + b;

                [AgentTool(Name = "add_doubles")]
                public static double Add(double a, double b) => a + b;
            }
            """);

        AssertCompilesOrIsDiagnosed(run, "Two overloads tagged [AgentTool] produced uncompilable code with no MYAG diagnostic.");
    }

    [Test]
    public void PrivateToolMethod_CompilesOrIsDiagnosed()
    {
        var run = Generate(Header + """
            public sealed class Hidden
            {
                [AgentTool]
                private static string Secret() => "s";
            }
            """);

        AssertCompilesOrIsDiagnosed(run, "A private [AgentTool] method produced uncompilable code with no MYAG diagnostic.");
    }
}
