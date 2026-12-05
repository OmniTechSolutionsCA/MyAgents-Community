using System.Diagnostics;
using System.Text.Json;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class TemplateScaffoldingTests
{
    [Test]
    public void Template_manifest_is_valid_and_declares_myagents_agent()
    {
        var repoRoot = FindRepoRoot();
        var templateJsonPath = Path.Combine(
            repoRoot,
            "MyAgents.Templates",
            "content",
            "myagents-agent",
            ".template.config",
            "template.json");

        Assert.That(File.Exists(templateJsonPath), Is.True, $"Missing template manifest: {templateJsonPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(templateJsonPath));
        var root = doc.RootElement;
        Assert.Multiple(() =>
        {
            Assert.That(root.GetProperty("shortName").GetString(), Is.EqualTo("myagents-agent"));
            Assert.That(root.GetProperty("sourceName").GetString(), Is.EqualTo("MyAgentsApp"));
            Assert.That(root.GetProperty("identity").GetString(), Is.EqualTo("MyAgents.Templates.Agent.CSharp"));
        });
    }

    [Test]
    public async Task Dotnet_new_installs_and_scaffolds_project_outside_repository()
    {
        var repoRoot = FindRepoRoot();
        var templateDir = Path.Combine(repoRoot, "MyAgents.Templates", "content", "myagents-agent");
        var tempRoot = Path.Combine(Path.GetTempPath(), $"myagents-tpl-test-{Guid.NewGuid():N}");
        var hiveDir = Path.Combine(tempRoot, "hive");
        var outputDir = Path.Combine(tempRoot, "DemoAgent");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var install = await RunDotnetAsync(
                $"new install \"{templateDir}\" --debug:custom-hive \"{hiveDir}\"",
                tempRoot);
            Assert.That(install.ExitCode, Is.EqualTo(0), $"dotnet new install failed:\n{install.Output}");

            var scaffold = await RunDotnetAsync(
                $"new myagents-agent -n DemoAgent -o \"{outputDir}\" --debug:custom-hive \"{hiveDir}\"",
                tempRoot);
            Assert.That(scaffold.ExitCode, Is.EqualTo(0), $"dotnet new myagents-agent failed:\n{scaffold.Output}");

            var csprojPath = Path.Combine(outputDir, "DemoAgent.csproj");
            var programPath = Path.Combine(outputDir, "Program.cs");
            var toolsPath = Path.Combine(outputDir, "AgentTools.cs");
            var readmePath = Path.Combine(outputDir, "README.md");

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(csprojPath), Is.True);
                Assert.That(File.Exists(programPath), Is.True);
                Assert.That(File.Exists(toolsPath), Is.True);
                Assert.That(File.Exists(readmePath), Is.True);
                Assert.That(File.ReadAllText(programPath), Does.Contain("namespace DemoAgent;"));
                Assert.That(File.ReadAllText(programPath), Does.Not.Contain("MyAgentsApp"));
                Assert.That(File.ReadAllText(csprojPath), Does.Contain("MyAgents.Core"));
                Assert.That(File.ReadAllText(csprojPath), Does.Contain("MyAgents.Runtime.Chat"));
            });
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    private static string FindRepoRoot()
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

    private static async Task<(int ExitCode, string Output)> RunDotnetAsync(string arguments, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo("dotnet", arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start dotnet process.");
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, stdout + Environment.NewLine + stderr);
    }
}
