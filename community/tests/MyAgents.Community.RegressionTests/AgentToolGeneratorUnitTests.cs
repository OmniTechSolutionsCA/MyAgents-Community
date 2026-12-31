using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using MyAgents.Core.Tools;

namespace MyAgents.Tests;

// Black-box tests for the published MyAgents.Generators 2.2.0 analyzer. The analyzer is loaded from
// the NuGet package folder (path supplied by the csproj as assembly metadata), run through Roslyn,
// and the emitted tools are then invoked through the public ITool contract.
//
// The JsonContext cases also run the System.Text.Json source generator from the installed .NET
// reference pack, so the context's Default is produced the same way as in a normal build.
[TestFixture]
public sealed class AgentToolGeneratorUnitTests
{
    private const string Header = """
        using System;
        using System.Collections.Generic;
        using System.Text.Json;
        using System.Text.Json.Serialization;
        using System.Text.Json.Serialization.Metadata;
        using System.Threading;
        using System.Threading.Tasks;
        using MyAgents.Core.Tools;

        namespace Sample.Tools;

        """;

    private const string OrderTypes = """
        public sealed class Order
        {
            public string Sku { get; set; } = "";
            public int Qty { get; set; }
        }

        [JsonSerializable(typeof(Order))]
        public partial class OrderJsonContext : JsonSerializerContext
        {
        }

        """;

    private const string MainSource = """
        public sealed class Calculator
        {
            [AgentTool(Description = "Adds two integers.")]
            public static int Add(int a, int b) => a + b;

            [AgentTool(Name = "shout", Description = "Upper-cases text.")]
            public static string Upper(string text) => text.ToUpperInvariant();

            [AgentTool(Description = "Greets someone.")]
            public static string Greet(string name = "world") => "hello " + name;

            // Not tagged: must not be exposed.
            public static int Helper(int x) => x;
        }

        public sealed class Counter
        {
            private int _count;

            [AgentTool(Description = "Increments and returns the count.")]
            public int Next() => ++_count;
        }

        public sealed class Echoer
        {
            [AgentTool(Description = "Echoes text.")]
            public static async Task<string> Echo(string text, CancellationToken cancellationToken)
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                return text;
            }
        }

        public sealed class Orders
        {
            [AgentTool(Description = "Places an order.", JsonContext = typeof(OrderJsonContext))]
            public static string Place(Order order) => order.Sku + " x" + order.Qty;
        }

        """;

    private static readonly Lazy<IIncrementalGenerator> Generator = new(() =>
        LoadGenerator(AnalyzerPath(), "MyAgents.Generators.AgentToolGenerator"));

    // Shipped in the .NET reference pack, not in a NuGet package. It is the generator a normal build runs.
    private static readonly Lazy<IIncrementalGenerator> JsonGenerator = new(() =>
        LoadGenerator(JsonGeneratorPath(), "System.Text.Json.SourceGeneration.JsonSourceGenerator"));

    private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(() =>
    {
        var builder = ImmutableArray.CreateBuilder<MetadataReference>();
        var trusted = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? string.Empty;
        foreach (var path in trusted.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            builder.Add(MetadataReference.CreateFromFile(path));
        }

        // MyAgents.Core supplies ITool and AgentToolAttribute.
        builder.Add(MetadataReference.CreateFromFile(typeof(AgentToolAttribute).Assembly.Location));
        return builder.ToImmutable();
    });

    private static readonly Lazy<GeneratorRun> Main = new(() => Generate(Header + OrderTypes + MainSource));

    private static readonly Lazy<Assembly> MainAssembly = new(() =>
    {
        var run = Main.Value;
        Assert.That(run.CompileErrors, Is.Empty, "Generated code for the main sample must compile.");
        return Emit(run.Compilation);
    });

    private static string Metadata(string key) =>
        typeof(AgentToolGeneratorUnitTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == key)
            .Value!;

    private static string AnalyzerPath()
    {
        var path = Metadata("MyAgentsGeneratorPath");
        Assert.That(File.Exists(path), Is.True, $"Published analyzer not found at '{path}'.");
        return path;
    }

    // Picks the newest reference pack of the running major version that ships the generator.
    private static string JsonGeneratorPath()
    {
        var packRoot = Path.Combine(Metadata("NetCoreTargetingPackRoot"), "Microsoft.NETCore.App.Ref");
        var major = $"{Environment.Version.Major}.";

        var candidates = Directory.GetDirectories(packRoot)
            .Select(Path.GetFileName)
            .Where(name => name!.StartsWith(major, StringComparison.Ordinal))
            .OrderByDescending(name => new Version(name!))
            .Select(name => Path.Combine(packRoot, name!, "analyzers", "dotnet", "cs", "System.Text.Json.SourceGeneration.dll"))
            .ToList();

        var path = candidates.FirstOrDefault(File.Exists);
        Assert.That(path, Is.Not.Null, $"No System.Text.Json.SourceGeneration.dll under '{packRoot}' for major version {major}.");
        return path!;
    }

    private static IIncrementalGenerator LoadGenerator(string path, string typeName)
    {
        var assembly = Assembly.LoadFrom(path);
        var type = assembly.GetType(typeName, throwOnError: true)!;
        return (IIncrementalGenerator)Activator.CreateInstance(type)!;
    }

    private sealed record GeneratorRun(
        ImmutableArray<Diagnostic> GeneratorDiagnostics,
        ImmutableArray<Diagnostic> CompileErrors,
        ImmutableArray<string> GeneratedFilePaths,
        Compilation Compilation);

    private static GeneratorRun Generate(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest), path: "Sample.cs");
        var compilation = CSharpCompilation.Create(
            "Sample",
            new[] { tree },
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[]
        {
            Generator.Value.AsSourceGenerator(),
            JsonGenerator.Value.AsSourceGenerator(),
        });
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var generatorDiagnostics);
        var result = driver.GetRunResult();

        var compileErrors = updated.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        var filePaths = result.GeneratedTrees.Select(t => t.FilePath).ToImmutableArray();
        return new GeneratorRun(generatorDiagnostics, compileErrors, filePaths, updated);
    }

    private static Assembly Emit(Compilation compilation)
    {
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        if (!emit.Success)
        {
            Assert.Fail("Emit failed: " + string.Join("; ", emit.Diagnostics.Select(d => d.ToString())));
        }

        return Assembly.Load(stream.ToArray());
    }

    private static Type Extensions(Assembly assembly, string owner) =>
        assembly.GetType($"Sample.Tools.{owner}AgentToolsExtensions")
        ?? throw new InvalidOperationException($"Extensions class for '{owner}' was not generated.");

    private static ITool StaticTool(string owner, string methodName) =>
        (ITool)Extensions(MainAssembly.Value, owner).GetMethod("As" + methodName + "Tool")!.Invoke(null, null)!;

    private static JsonElement Schema(ITool tool)
    {
        Assert.That(tool.ParametersSchemaJson, Is.Not.Null, $"Tool '{tool.Name}' has no parameter schema.");
        return JsonDocument.Parse(tool.ParametersSchemaJson!).RootElement.Clone();
    }

    [Test]
    public void StaticTools_ExposeAttributeNameAndDescription()
    {
        var add = StaticTool("Calculator", "Add");
        var shout = StaticTool("Calculator", "Upper");
        var greet = StaticTool("Calculator", "Greet");

        Assert.Multiple(() =>
        {
            Assert.That(add.Name, Is.EqualTo("Add"));
            Assert.That(add.Description, Is.EqualTo("Adds two integers."));
            Assert.That(shout.Name, Is.EqualTo("shout"), "AgentTool(Name) overrides the method name.");
            Assert.That(shout.Description, Is.EqualTo("Upper-cases text."));
            Assert.That(greet.Description, Is.EqualTo("Greets someone."));
        });
    }

    [Test]
    public async Task StaticTool_InvokesMethodAndFormatsResult()
    {
        var add = StaticTool("Calculator", "Add");
        var shout = StaticTool("Calculator", "Upper");

        var sum = await add.InvokeAsync("{\"a\":2,\"b\":3}");
        var upper = await shout.InvokeAsync("{\"text\":\"abc\"}");

        Assert.Multiple(() =>
        {
            Assert.That(sum, Is.EqualTo("5"));
            Assert.That(upper, Is.EqualTo("ABC"));
        });
    }

    [Test]
    public void ParametersSchema_ListsPrimitiveParametersAsRequiredIntegers()
    {
        var schema = Schema(StaticTool("Calculator", "Add"));

        var properties = schema.GetProperty("properties");
        Assert.That(properties.TryGetProperty("a", out var a), Is.True);
        Assert.That(properties.TryGetProperty("b", out _), Is.True);
        Assert.That(a.GetProperty("type").GetString(), Is.EqualTo("integer"));

        var required = schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.That(required, Does.Contain("a").And.Contain("b"));
    }

    [Test]
    public async Task OptionalParameter_UsesDeclaredDefault_WhenArgumentIsAbsent()
    {
        var greet = StaticTool("Calculator", "Greet");

        var defaulted = await greet.InvokeAsync("{}");
        var named = await greet.InvokeAsync("{\"name\":\"Ada\"}");

        Assert.Multiple(() =>
        {
            Assert.That(defaulted, Is.EqualTo("hello world"));
            Assert.That(named, Is.EqualTo("hello Ada"));
        });
    }

    [Test]
    public async Task MissingRequiredArgument_ThrowsArgumentException()
    {
        var add = StaticTool("Calculator", "Add");

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => add.InvokeAsync("{\"a\":1}").AsTask());
        Assert.That(ex!.Message, Does.Contain("Missing required argument 'b'"));
    }

    [Test]
    public async Task WrongTypedArgument_ThrowsJsonException()
    {
        var add = StaticTool("Calculator", "Add");

        await Assert.ThrowsAsync<JsonException>(() => add.InvokeAsync("{\"a\":\"not-a-number\",\"b\":1}").AsTask());
    }

    [Test]
    public async Task InvalidJson_IsTreatedAsEmptyArguments_SoRequiredArgumentIsReported()
    {
        var add = StaticTool("Calculator", "Add");

        // Documented behaviour (mirrors DelegateTool): malformed JSON becomes an empty argument object.
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => add.InvokeAsync("{not json").AsTask());
        Assert.That(ex!.Message, Does.Contain("Missing required argument 'a'"));
    }

    [Test]
    public void UntaggedMethod_IsNotExposed()
    {
        var assembly = MainAssembly.Value;
        var helperTypes = assembly.GetTypes().Where(t => t.Name.Contains("Helper", StringComparison.Ordinal)).ToList();
        Assert.That(helperTypes, Is.Empty, "A method without [AgentTool] must not produce a tool class.");
        Assert.That(Extensions(assembly, "Calculator").GetMethod("AsHelperTool"), Is.Null);

        var tools = (IReadOnlyList<ITool>)Extensions(assembly, "Calculator").GetMethod("AsAgentTools")!.Invoke(null, null)!;
        Assert.That(tools.Select(t => t.Name), Is.EquivalentTo(new[] { "Add", "shout", "Greet" }));
    }

    [Test]
    public async Task InstanceTool_BindsToTheTargetInstance()
    {
        var assembly = MainAssembly.Value;
        var counter = Activator.CreateInstance(assembly.GetType("Sample.Tools.Counter")!)!;
        var next = (ITool)Extensions(assembly, "Counter").GetMethod("AsNextTool")!.Invoke(null, new[] { counter })!;

        var first = await next.InvokeAsync("{}");
        var second = await next.InvokeAsync("{}");

        Assert.Multiple(() =>
        {
            Assert.That(next.Name, Is.EqualTo("Next"));
            Assert.That(first, Is.EqualTo("1"));
            Assert.That(second, Is.EqualTo("2"), "The tool must keep state on the bound instance.");
        });

        // A second tool bound to the same instance sees the same state.
        var again = (ITool)Extensions(assembly, "Counter").GetMethod("AsNextTool")!.Invoke(null, new[] { counter })!;
        Assert.That(await again.InvokeAsync("{}"), Is.EqualTo("3"));
    }

    [Test]
    public void InstanceTool_NullTarget_ThrowsArgumentNull()
    {
        var method = Extensions(MainAssembly.Value, "Counter").GetMethod("AsNextTool")!;

        var ex = Assert.Throws<TargetInvocationException>(() => method.Invoke(null, new object?[] { null }));
        Assert.That(ex!.InnerException, Is.TypeOf<ArgumentNullException>());
    }

    [Test]
    public async Task CancellationTokenParameter_IsNotAnArgument_AndIsForwardedToTheMethod()
    {
        var echo = StaticTool("Echoer", "Echo");
        var propertyNames = Schema(echo).GetProperty("properties").EnumerateObject().Select(p => p.Name).ToList();
        var echoed = await echo.InvokeAsync("{\"text\":\"hi\"}");

        Assert.Multiple(() =>
        {
            Assert.That(propertyNames, Is.EqualTo(new[] { "text" }));
            Assert.That(echoed, Is.EqualTo("hi"));
        });

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => echo.InvokeAsync("{\"text\":\"hi\"}", cts.Token).AsTask());
    }

    [Test]
    public void DeclaredJsonContext_ProducesNoMyAgentsDiagnostics()
    {
        var mine = Main.Value.GeneratorDiagnostics.Where(d => d.Id.StartsWith("MYAG", StringComparison.Ordinal)).ToList();

        Assert.That(mine, Is.Empty);
    }

    [Test]
    public async Task ComplexParameter_WithDeclaredJsonContext_RoundTripsThroughTheContext()
    {
        var place = StaticTool("Orders", "Place");

        var required = Schema(place).GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList();
        var placed = await place.InvokeAsync("{\"order\":{\"Sku\":\"A1\",\"Qty\":2}}");

        Assert.Multiple(() =>
        {
            Assert.That(required, Does.Contain("order"));
            Assert.That(placed, Is.EqualTo("A1 x2"));
        });
    }

    [Test]
    public void HintFile_IsNamedAfterNamespaceAndType()
    {
        var paths = Main.Value.GeneratedFilePaths;

        Assert.That(paths.Any(p => p.EndsWith("Calculator_AgentTools.g.cs", StringComparison.Ordinal)), Is.True,
            "Expected a hint file ending in Calculator_AgentTools.g.cs. Got: " + string.Join(", ", paths));
    }

    [Test]
    public async Task ComplexParameterWithoutJsonContext_ReportsMYAG002AsWarning_AndStillWorksViaReflection()
    {
        const string Source = Header + """
            public sealed class Order
            {
                public string Sku { get; set; } = "";
                public int Qty { get; set; }
            }

            public sealed class Shipper
            {
                [AgentTool(Description = "Ships an order.")]
                public static string Ship(Order order) => order.Sku + " shipped";
            }
            """;

        var run = Generate(Source);

        var warning = run.GeneratorDiagnostics.SingleOrDefault(d => d.Id == "MYAG002");
        Assert.That(warning, Is.Not.Null, "Expected MYAG002 for a complex parameter with no JsonContext.");
        Assert.That(warning!.Severity, Is.EqualTo(DiagnosticSeverity.Warning));
        Assert.That(run.CompileErrors, Is.Empty);

        var ship = (ITool)Extensions(Emit(run.Compilation), "Shipper").GetMethod("AsShipTool")!.Invoke(null, null)!;
        Assert.That(await ship.InvokeAsync("{\"order\":{\"Sku\":\"B\",\"Qty\":1}}"), Is.EqualTo("B shipped"));
    }

    [Test]
    public void ComplexParameterMissingFromJsonContext_ReportsMYAG001AsError()
    {
        const string Source = Header + OrderTypes + """
            public sealed class Invoice
            {
                public decimal Total { get; set; }
            }

            public sealed class Billing
            {
                [AgentTool(Description = "Bills an invoice.", JsonContext = typeof(OrderJsonContext))]
                public static string Bill(Invoice invoice) => "billed";
            }
            """;

        var run = Generate(Source);

        var error = run.GeneratorDiagnostics.SingleOrDefault(d => d.Id == "MYAG001");
        Assert.That(error, Is.Not.Null, "Expected MYAG001 when the parameter type is not in the JsonContext.");
        Assert.That(error!.Severity, Is.EqualTo(DiagnosticSeverity.Error));
    }
}
