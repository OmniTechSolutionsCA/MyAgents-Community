using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

/// <summary>
/// Shared helpers for exercising <c>dotnet new myagents-agent</c> in an isolated template hive and building
/// the generated project against the already-built in-repo MyAgents projects (no MyAgents NuGet feed required).
/// </summary>
internal static class TemplateTestSupport
{
    private static readonly Regex s_myAgentsPackageReference = new(
        @"<PackageReference Include=""(MyAgents\.[^""]+)"" Version=""[^""]+"" />",
        RegexOptions.CultureInvariant);

    /// <summary>Matches commented-out wiring such as <c>// services.AddX()</c> or <c>// app.MapX()</c>.</summary>
    public static readonly Regex CommentedOutWiring = new(
        @"^\s*//\s*(services|builder|app)\.",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    public static string TemplateDirectory =>
        Path.Combine(FindRepoRoot(), "MyAgents.Templates", "content", "myagents-agent");

    public static string FindRepoRoot()
    {
        var current = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "MyAgents.Community.slnx")))
                return current.FullName;
            current = current.Parent;
        }

        throw new InvalidOperationException("Could not locate MyAgents.Community.slnx from test directory.");
    }

    public static async Task<(int ExitCode, string Output)> RunDotnetAsync(
        string arguments,
        string workingDirectory,
        TimeSpan? timeout = null)
    {
        var startInfo = new ProcessStartInfo("dotnet", arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        // Persistent MSBuild nodes, the MSBuild server, and the shared compiler server outlive `dotnet build` and
        // inherit the redirected stdout/stderr handles, which would keep the reads below open forever.
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        startInfo.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        startInfo.Environment["UseSharedCompilation"] = "false";

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start dotnet process.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"'dotnet {arguments}' did not finish within {(timeout ?? TimeSpan.FromMinutes(3)).TotalSeconds:0}s.");
        }

        return (process.ExitCode, await stdoutTask + Environment.NewLine + await stderrTask);
    }

    /// <summary>Returns the <c>Sdk</c> attribute of the generated project file.</summary>
    public static string ReadProjectSdk(string csprojPath) =>
        XDocument.Load(csprojPath).Root?.Attribute("Sdk")?.Value
        ?? throw new InvalidOperationException($"No Sdk attribute in {csprojPath}.");

    /// <summary>Returns every <c>PackageReference Include</c> value of the generated project file.</summary>
    public static IReadOnlyList<string> ReadPackageReferences(string csprojPath) =>
        XDocument.Load(csprojPath)
            .Descendants("PackageReference")
            .Select(e => e.Attribute("Include")?.Value ?? string.Empty)
            .ToList();

    /// <summary>
    /// Builds the generated project with the real .NET SDK (implicit usings, SDK selection, and package
    /// dependency closure all apply) after swapping each <c>MyAgents.*</c> package for a project reference to the
    /// already-built in-repo project. Warnings are treated as errors.
    /// </summary>
    /// <remarks>
    /// <c>BuildProjectReferences=false</c> reuses the repository's existing build output for the current test
    /// configuration instead of rebuilding the solution from inside its own test run. <c>RestoreRecursive=false</c>
    /// keeps restore from rewriting the referenced projects' <c>obj</c> assets, so several generated projects can build
    /// concurrently without racing on shared files.
    /// </remarks>
    public static async Task<(int ExitCode, string Output)> BuildGeneratedProjectAsync(string csprojPath)
    {
        var repoRoot = FindRepoRoot();
        var project = File.ReadAllText(csprojPath);
        var rewritten = s_myAgentsPackageReference.Replace(project, match =>
        {
            var name = match.Groups[1].Value;
            var path = Path.Combine(repoRoot, name, $"{name}.csproj");
            Assert.That(File.Exists(path), Is.True, $"Generated project references unknown package '{name}'.");
            return name == "MyAgents.Generators"
                ? $@"<ProjectReference Include=""{path}"" OutputItemType=""Analyzer"" ReferenceOutputAssembly=""false"" />"
                : $@"<ProjectReference Include=""{path}"" />";
        });
        File.WriteAllText(csprojPath, rewritten);

        return await RunDotnetAsync(
            $"build \"{csprojPath}\" -c {CurrentConfiguration()} -nologo -nodeReuse:false -p:UseSharedCompilation=false " +
            "-p:BuildProjectReferences=false -p:RestoreRecursive=false -p:TreatWarningsAsErrors=true",
            Path.GetDirectoryName(csprojPath)!);
    }

    /// <summary>The build configuration of the running test assembly (<c>bin/{Configuration}/{tfm}</c>).</summary>
    public static string CurrentConfiguration() =>
        new DirectoryInfo(TestContext.CurrentContext.TestDirectory).Parent?.Name
        ?? throw new InvalidOperationException("Could not determine the test build configuration.");
}
