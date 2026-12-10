using System.Text.Json;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0010 §5.1 (R1) and §5.2 (R2): <c>dotnet new myagents-agent</c> options must be accepted under their
/// documented kebab-case names and must generate real wiring that builds rather than commented-out code.
/// </summary>
/// <remarks>
/// Every variant is generated once, sequentially, in <see cref="InstallTemplateAndGenerateVariants"/> (the template
/// engine's hive is not safe for concurrent writers); the expensive SDK builds then run in parallel.
/// </remarks>
[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class TemplateOptionsTests
{
    private const string ConsoleSdk = "Microsoft.NET.Sdk";
    private const string WebSdk = "Microsoft.NET.Sdk.Web";

    private const string Hosting = "Microsoft.Extensions.Hosting";

    // System.Text.Json is pinned explicitly: the transitive 11.0.0 is affected by CVE-2026-128145 (RFC 0012 R5).
    private static readonly string[] s_basePackages =
        ["MyAgents.Core", "MyAgents.Agents", "MyAgents.Runtime.Chat", "MyAgents.Generators", "System.Text.Json"];

    private readonly Dictionary<string, (int ExitCode, string Output)> _generated = new(StringComparer.Ordinal);
    private string _tempRoot = null!;
    private string _hiveDir = null!;

    [OneTimeSetUp]
    public async Task InstallTemplateAndGenerateVariants()
    {
        // Work inside the repository, not the system temp directory. The generated project references the repository's
        // projects by absolute path, and MSBuild relativises references against the project directory: on macOS the
        // temp directory (/var/folders/...) is a symlink target of the repository path (/Users/...), so the computed
        // relative path does not resolve and the build fails with MSB3202. Staying under the repository also avoids
        // cross-volume references on Windows.
        _tempRoot = Path.Combine(
            TemplateTestSupport.FindRepoRoot(), "artifacts", "template-tests", Guid.NewGuid().ToString("N"));
        _hiveDir = Path.Combine(_tempRoot, "hive");
        Directory.CreateDirectory(_tempRoot);

        // Stop MSBuild from inheriting the repository's Directory.Build.props and Directory.Packages.props: a generated
        // project is a standalone consumer, not a member of this repository's build. Without these stubs, central
        // package management rejects the template's pinned versions (NU1008).
        File.WriteAllText(Path.Combine(_tempRoot, "Directory.Build.props"), "<Project />");
        File.WriteAllText(Path.Combine(_tempRoot, "Directory.Packages.props"), "<Project />");

        var install = await TemplateTestSupport.RunDotnetAsync(
            $"new install \"{TemplateTestSupport.TemplateDirectory}\" --debug:custom-hive \"{_hiveDir}\"",
            _tempRoot);
        Assert.That(install.ExitCode, Is.EqualTo(0), $"dotnet new install failed:\n{install.Output}");

        foreach (var variant in OptionMatrix())
        {
            var name = (string)variant.Arguments[0]!;
            var projectName = $"Gen{name}";
            _generated[name] = await NewAsync(projectName, Path.Combine(_tempRoot, projectName), (string)variant.Arguments[1]!);
        }

        _generated["Flags"] = await NewAsync("Flags", Path.Combine(_tempRoot, "Flags"), "--backend sqlite --aspire --with-schedules");
    }

    [OneTimeTearDown]
    public void DeleteTempRoot()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch (IOException) { /* best-effort cleanup */ }
    }

    [Test]
    public void Dotnetcli_host_json_maps_every_camelCase_parameter_to_a_kebab_case_long_name()
    {
        var configDir = Path.Combine(TemplateTestSupport.TemplateDirectory, ".template.config");
        var hostPath = Path.Combine(configDir, "dotnetcli.host.json");
        Assert.That(File.Exists(hostPath), Is.True, "dotnetcli.host.json is required to expose kebab-case option names.");

        using var template = JsonDocument.Parse(File.ReadAllText(Path.Combine(configDir, "template.json")));
        using var host = JsonDocument.Parse(File.ReadAllText(hostPath));
        var symbolInfo = host.RootElement.GetProperty("symbolInfo");

        Assert.That(symbolInfo.GetProperty("withSchedules").GetProperty("longName").GetString(), Is.EqualTo("with-schedules"));

        foreach (var symbol in template.RootElement.GetProperty("symbols").EnumerateObject())
        {
            if (symbol.Value.GetProperty("type").GetString() != "parameter" || !symbol.Name.Any(char.IsUpper))
                continue;

            Assert.That(
                symbolInfo.TryGetProperty(symbol.Name, out var info) && info.TryGetProperty("longName", out _),
                Is.True,
                $"Parameter '{symbol.Name}' needs a kebab-case longName in dotnetcli.host.json.");
        }
    }

    [Test]
    public void Documented_kebab_case_flags_are_accepted()
    {
        var result = _generated["Flags"];

        Assert.That(result.ExitCode, Is.EqualTo(0), result.Output);
    }

    public static IEnumerable<TestCaseData> OptionMatrix()
    {
        yield return Case("Default", "", ConsoleSdk, kind: "console");
        yield return Case("Sqlite", "--backend sqlite", ConsoleSdk, kind: "worker",
            Hosting, "MyAgents.Runtime.Workers", "MyAgents.Runtime.Workers.Sqlite");
        yield return Case("Postgres", "--backend postgres", ConsoleSdk, kind: "worker",
            Hosting, "MyAgents.Runtime.Workers", "MyAgents.Runtime.Workers.Postgres");
        yield return Case("InMemorySchedules", "--with-schedules", ConsoleSdk, kind: "worker",
            Hosting, "MyAgents.Runtime.Workers", "MyAgents.Runtime.Workers.Sqlite");
        yield return Case("SqliteSchedules", "--backend sqlite --with-schedules", ConsoleSdk, kind: "worker",
            Hosting, "MyAgents.Runtime.Workers", "MyAgents.Runtime.Workers.Sqlite");
        yield return Case("PostgresSchedules", "--backend postgres --with-schedules", ConsoleSdk, kind: "worker",
            Hosting, "MyAgents.Runtime.Workers", "MyAgents.Runtime.Workers.Postgres");
        yield return Case("Aspire", "--aspire", WebSdk, kind: "web", "MyAgents.Aspire", "MyAgents.AspNetCore");
        yield return Case("AspireSchedules", "--aspire --with-schedules", WebSdk, kind: "web", "MyAgents.Aspire", "MyAgents.AspNetCore");
        yield return Case("AspireOverridesSqlite", "--backend sqlite --aspire", WebSdk, kind: "web", "MyAgents.Aspire", "MyAgents.AspNetCore");

        static TestCaseData Case(string name, string args, string sdk, string kind, params string[] extraPackages) =>
            new TestCaseData(name, args, sdk, kind, extraPackages).SetName($"Template_option_{name}_builds_with_real_wiring");
    }

    [TestCaseSource(nameof(OptionMatrix))]
    public async Task Template_option_builds_with_real_wiring(
        string name,
        string args,
        string expectedSdk,
        string kind,
        string[] extraPackages)
    {
        var projectName = $"Gen{name}";
        var output = Path.Combine(_tempRoot, projectName);
        var result = _generated[name];
        Assert.That(result.ExitCode, Is.EqualTo(0), result.Output);

        var csproj = Path.Combine(output, $"{projectName}.csproj");
        var programPath = Path.Combine(output, "Program.cs");
        var program = File.ReadAllText(programPath);
        var allSources = string.Join(
            Environment.NewLine,
            Directory.EnumerateFiles(output, "*.cs").Select(File.ReadAllText));

        var sdk = TemplateTestSupport.ReadProjectSdk(csproj);
        var packages = TemplateTestSupport.ReadPackageReferences(csproj);

        Assert.Multiple(() =>
        {
            Assert.That(sdk, Is.EqualTo(expectedSdk));
            Assert.That(packages, Is.Unique, "Duplicate PackageReference entries.");
            Assert.That(packages, Is.EquivalentTo(s_basePackages.Concat(extraPackages)));

            Assert.That(TemplateTestSupport.CommentedOutWiring.IsMatch(allSources), Is.False, "Generated code must not contain commented-out wiring.");
            Assert.That(allSources, Does.Not.Contain("//#"), "Template directives must not leak into generated code.");
            Assert.That(allSources, Does.Not.Contain("MyAgentsApp"), "sourceName must be replaced everywhere.");
            Assert.That(program, Does.Contain($"namespace {projectName};").Or.Contain("using " + projectName + ";"));

            switch (kind)
            {
                case "console":
                    Assert.That(program, Does.Contain("BuildServiceProvider"));
                    Assert.That(File.Exists(Path.Combine(output, "AgentTurnRunHandler.cs")), Is.False);
                    break;
                case "worker":
                    Assert.That(program, Does.Contain("Host.CreateApplicationBuilder"));
                    Assert.That(program, Does.Contain("AddMyAgentsRunWorker()"));
                    Assert.That(program, Does.Contain("AgentTurnRunHandler"));
                    break;
                case "web":
                    Assert.That(program, Does.Contain("WebApplication.CreateBuilder"));
                    Assert.That(program, Does.Contain("AddMyAgentsAspire("));
                    Assert.That(program, Does.Contain("MapMyAgentsControlPlane("));
                    Assert.That(program, Does.Contain("TenantResolver"));
                    Assert.That(program, Does.Contain("MapHealthChecks("));
                    break;
            }

            var schedules = args.Contains("--with-schedules", StringComparison.Ordinal);
            if (kind == "worker")
            {
                Assert.That(program.Contains("AddMyAgentsRunScheduler()", StringComparison.Ordinal), Is.EqualTo(schedules));
                Assert.That(program.Contains("AgentScheduleDefinition", StringComparison.Ordinal), Is.EqualTo(schedules));
            }

            if (kind == "web")
            {
                Assert.That(program, Does.Contain($"EnableScheduler = {(schedules ? "true" : "false")}"));
            }
        });

        var build = await TemplateTestSupport.BuildGeneratedProjectAsync(csproj);
        Assert.That(
            build.ExitCode,
            Is.EqualTo(0),
            "Generated project must build with the .NET SDK with 0 errors and 0 warnings:" + Environment.NewLine + build.Output);
    }

    private Task<(int ExitCode, string Output)> NewAsync(string projectName, string output, string args) =>
        TemplateTestSupport.RunDotnetAsync(
            $"new myagents-agent -n {projectName} -o \"{output}\" {args} --debug:custom-hive \"{_hiveDir}\"",
            _tempRoot);
}
