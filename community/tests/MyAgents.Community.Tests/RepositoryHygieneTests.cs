using System.Diagnostics;
using System.Reflection.Metadata;
using System.Text.Json;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0010 §6.2/§6.4/§6.5 (R6, R8, R9): packaging and tooling invariants that are cheap to check and expensive to
/// discover after a release.
/// </summary>
[TestFixture]
public sealed class RepositoryHygieneTests
{
    [Test]
    public void Template_pins_MyAgents_packages_to_the_repository_version_and_others_to_central_pins()
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var repoVersion = XDocument.Load(Path.Combine(root, "Directory.Build.props"))
            .Descendants("Version").Single().Value;
        var centralPins = XDocument.Load(Path.Combine(root, "Directory.Packages.props"))
            .Descendants("PackageVersion")
            .ToDictionary(e => e.Attribute("Include")!.Value, e => e.Attribute("Version")!.Value, StringComparer.OrdinalIgnoreCase);

        var references = ReadTemplatePackageReferences();

        Assert.That(references, Is.Not.Empty);
        Assert.Multiple(() =>
        {
            foreach (var (name, version) in references)
            {
                if (name.StartsWith("MyAgents.", StringComparison.Ordinal))
                {
                    Assert.That(version, Is.EqualTo(repoVersion), $"{name} must match Directory.Build.props <Version>.");
                }
                else
                {
                    Assert.That(centralPins.TryGetValue(name, out var pinned), Is.True, $"{name} has no central pin in Directory.Packages.props.");
                    Assert.That(version, Is.EqualTo(pinned), $"{name} must match its Directory.Packages.props pin.");
                }
            }
        });
    }

    [Test]
    public void Template_references_only_packages_that_ship_from_this_repository()
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var myAgents = ReadTemplatePackageReferences()
            .Select(r => r.Name)
            .Where(n => n.StartsWith("MyAgents.", StringComparison.Ordinal))
            .Distinct();

        foreach (var name in myAgents)
            Assert.That(File.Exists(Path.Combine(root, name, $"{name}.csproj")), Is.True, $"{name} is not a project in this repository.");
    }

    [Test]
    public void Aspire_package_does_not_depend_on_AspNetCore()
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var csproj = XDocument.Load(Path.Combine(root, "MyAgents.Aspire", "MyAgents.Aspire.csproj"));
        Assert.That(csproj.Descendants("FrameworkReference"), Is.Empty, "MyAgents.Aspire must not pull in the ASP.NET Core shared framework.");

        var referenced = ReferencedAssemblyNames(typeof(MyAgents.Aspire.MyAgentsAspireOptions).Assembly.Location);
        Assert.That(referenced.Where(n => n.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)), Is.Empty);
    }

    [Test]
    public void AspNetCore_package_depends_only_on_Core_among_MyAgents_packages()
    {
        var referenced = ReferencedAssemblyNames(typeof(MyAgents.AspNetCore.MyAgentsControlPlaneEndpointOptions).Assembly.Location);

        Assert.That(referenced.Where(n => n.StartsWith("MyAgents.", StringComparison.Ordinal)), Is.EqualTo(new[] { "MyAgents.Core" }));
    }

    /// <summary>
    /// RFC 0012 R11: the repository claims Source Link, so the shipped symbols must actually carry a SourceLink document.
    /// </summary>
    [Test]
    public void Packed_symbols_embed_a_sourcelink_document()
    {
        var assemblyPath = typeof(RepositoryHygieneTests).Assembly.Location;
        var pdbPath = Path.ChangeExtension(assemblyPath, ".pdb");
        Assert.That(File.Exists(pdbPath), Is.True, $"Expected a portable PDB next to {assemblyPath}.");

        using var stream = File.OpenRead(pdbPath);
        using var provider = MetadataReaderProvider.FromPortablePdbStream(stream);
        var reader = provider.GetMetadataReader();
        var sourceLinkKind = new Guid("CC110556-A091-4D38-9FEC-25AB9A351A6A");

        var hasSourceLink = reader
            .GetCustomDebugInformation(EntityHandle.ModuleDefinition)
            .Select(reader.GetCustomDebugInformation)
            .Any(information => reader.GetGuid(information.Kind) == sourceLinkKind);

        Assert.That(hasSourceLink, Is.True,
            "The assembly carries no SourceLink document, so README's debugging/source-link claim is false. " +
            "Reference Microsoft.SourceLink.GitHub for packable projects.");
    }

    /// <summary>RFC 0010 §6.9 (R13): Core stays provider-neutral, so no package that depends on it inherits SQLite.</summary>
    [Test]
    public void Core_package_does_not_depend_on_Sqlite()
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var csproj = XDocument.Load(Path.Combine(root, "MyAgents.Core", "MyAgents.Core.csproj"));
        Assert.That(
            csproj.Descendants("PackageReference").Select(r => (string?)r.Attribute("Include")),
            Has.None.StartsWith("Microsoft.Data.Sqlite").And.None.StartsWith("SQLitePCLRaw"));

        var referenced = ReferencedAssemblyNames(typeof(MyAgents.Core.Workflows.IWorkflowCheckpointer).Assembly.Location);
        Assert.That(referenced.Where(n => n.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)), Is.Empty);
    }

    [Test]
    public void Sqlite_workflow_checkpointer_ships_from_its_own_package()
    {
        var assembly = typeof(MyAgents.Workflows.Sqlite.SqliteCheckpointer).Assembly;
        Assert.That(assembly.GetName().Name, Is.EqualTo("MyAgents.Workflows.Sqlite"));
        Assert.That(
            ReferencedAssemblyNames(assembly.Location).Where(n => n.StartsWith("MyAgents.", StringComparison.Ordinal)),
            Is.EqualTo(new[] { "MyAgents.Core" }));
    }

    /// <summary>RFC 0010 §6.11 (R15): the memory abstractions and retrieval package does not carry SQLite either.</summary>
    [Test]
    public void Memory_package_does_not_depend_on_Sqlite()
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var csproj = XDocument.Load(Path.Combine(root, "MyAgents.Memory", "MyAgents.Memory.csproj"));
        Assert.That(
            csproj.Descendants("PackageReference").Select(r => (string?)r.Attribute("Include")),
            Has.None.StartsWith("Microsoft.Data.Sqlite").And.None.StartsWith("SQLitePCLRaw"));

        var referenced = ReferencedAssemblyNames(typeof(MyAgents.Memory.HybridMemoryRetriever).Assembly.Location);
        Assert.That(referenced.Where(n => n.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)), Is.Empty);
    }

    [Test]
    public void Sqlite_memory_store_ships_from_its_own_package()
    {
        var assembly = typeof(MyAgents.Memory.Sqlite.SqliteMemoryStore).Assembly;
        Assert.That(assembly.GetName().Name, Is.EqualTo("MyAgents.Memory.Sqlite"));
        Assert.That(
            ReferencedAssemblyNames(assembly.Location).Where(n => n.StartsWith("MyAgents.", StringComparison.Ordinal)).Order(),
            Is.EqualTo(new[] { "MyAgents.Core", "MyAgents.Memory" }));
    }

    [TestCase("MyAgents.Core.dll", "MyAgents.Core.approved.txt")]
    [TestCase("MyAgents.Workflows.Sqlite.dll", "MyAgents.Workflows.Sqlite.approved.txt")]
    [TestCase("MyAgents.Memory.Sqlite.dll", "MyAgents.Memory.Sqlite.approved.txt")]
    [TestCase("MyAgents.Aspire.dll", "MyAgents.Aspire.approved.txt")]
    [TestCase("MyAgents.AspNetCore.dll", "MyAgents.AspNetCore.approved.txt")]
    public async Task PublicApiSnapshotTool_reproduces_the_approved_baseline(string assemblyFile, string baselineFile)
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var testDirectory = TestContext.CurrentContext.TestDirectory;
        var tool = Path.Combine(root, "eng", "PublicApiSnapshotTool", "bin", TemplateTestSupport.CurrentConfiguration(),
            new DirectoryInfo(testDirectory).Name, "PublicApiSnapshotTool.dll");
        Assert.That(File.Exists(tool), Is.True, $"Build the solution first; missing {tool}.");

        var output = Path.Combine(Path.GetTempPath(), $"myagents-api-{Guid.NewGuid():N}.txt");
        try
        {
            var (exitCode, log) = await TemplateTestSupport.RunDotnetAsync(
                $"\"{tool}\" \"{Path.Combine(testDirectory, assemblyFile)}\" \"{output}\"",
                testDirectory,
                TimeSpan.FromMinutes(1));
            Assert.That(exitCode, Is.Zero, log);

            var expected = Normalize(await File.ReadAllTextAsync(Path.Combine(testDirectory, "Baselines", baselineFile)));
            var actual = Normalize(await File.ReadAllTextAsync(output));
            Assert.That(actual, Is.EqualTo(expected));
        }
        finally
        {
            File.Delete(output);
        }

        static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
    }

    /// <summary>
    /// Reads every <c>PackageReference</c> across all template branches. The raw template is not well-formed XML
    /// (its <c>Sdk</c> is chosen by a template conditional), so it is scanned textually.
    /// </summary>
    /// <summary>
    /// RFC 0012 R4: README, SUPPORT and SECURITY must quote one support policy. `SUPPORT.md` holds the machine-readable
    /// values; the other documents must agree with them and with the repository version.
    /// </summary>
    [Test]
    public void Support_policy_documents_agree_with_the_repository_version()
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var support = File.ReadAllText(Path.Combine(root, "SUPPORT.md"));
        var readme = File.ReadAllText(Path.Combine(root, "README.md"));
        var security = File.ReadAllText(Path.Combine(root, "SECURITY.md"));

        var metadata = Regex.Match(
            support,
            @"<!--\s*myagents-support:\s*published=(?<published>[0-9]+\.[0-9]+\.[0-9]+);\s*current-major=(?<current>[0-9]+);\s*previous-major=(?<previous>[0-9]+);\s*window-months=(?<window>[0-9]+)\s*-->");
        Assert.That(metadata.Success, Is.True,
            "SUPPORT.md must keep the machine-readable `myagents-support` metadata block.");

        var published = metadata.Groups["published"].Value;
        var currentMajor = metadata.Groups["current"].Value;
        var windowMonths = int.Parse(metadata.Groups["window"].Value, System.Globalization.CultureInfo.InvariantCulture);

        var repositoryVersion = XDocument.Load(Path.Combine(root, "Directory.Build.props"))
            .Descendants("Version").Single().Value;
        var repositoryMajor = int.Parse(repositoryVersion.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture);

        Assert.Multiple(() =>
        {
            Assert.That(windowMonths, Is.GreaterThan(0), "The support window must be a positive number of months.");
            Assert.That(int.Parse(published.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture),
                Is.EqualTo(int.Parse(currentMajor, System.Globalization.CultureInfo.InvariantCulture)),
                "The published version must belong to the current major line.");
            Assert.That(repositoryMajor, Is.EqualTo(int.Parse(currentMajor, System.Globalization.CultureInfo.InvariantCulture))
                    .Or.EqualTo(int.Parse(currentMajor, System.Globalization.CultureInfo.InvariantCulture) + 1),
                "The repository version must be the current line or the next major in development.");

            // README badges quote the published version.
            Assert.That(readme, Does.Contain($"release-{published}"),
                "README's release badge must show the published version from SUPPORT.md.");
            Assert.That(readme, Does.Contain($"status-GA%20{published}"),
                "README's status badge must show the published version from SUPPORT.md.");

            // README prose must not claim a different GA version.
            var gaClaim = Regex.Match(readme, @"General Availability \(GA\) (?<version>[0-9]+\.[0-9]+\.[0-9]+)");
            Assert.That(gaClaim.Success, Is.False,
                "README must not restate a GA version in prose; state the current line and link to the support policy.");

            // SUPPORT and SECURITY must name the current line and link to the policy.
            Assert.That(support, Does.Contain($"{currentMajor}.x"));
            Assert.That(security, Does.Contain($"{currentMajor}.x"));
            Assert.That(security, Does.Contain("support-and-versioning"),
                "SECURITY.md must link to the support policy.");
            Assert.That(support, Does.Not.Contain("currently unreleased"),
                "SUPPORT.md must describe the published line, not an unreleased project.");
        });
    }

    /// <summary>RFC 0012 R10: every breaking change names its migration note, and every note exists.</summary>
    [Test]
    public void Every_breaking_change_links_to_a_migration_note()
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var changelog = File.ReadAllLines(Path.Combine(root, "CHANGELOG.md"));
        var guide = File.ReadAllText(Path.Combine(root, "docs-src", "docs", "releases", "2.0-migration.md"));

        var anchors = guide
            .Split('\n')
            .Where(line => line.StartsWith("## ", StringComparison.Ordinal))
            .Select(line => Slug(line[3..]))
            .ToHashSet(StringComparer.Ordinal);

        // Every breaking entry carries a migration link, whichever section it lives in: while a release is being
        // prepared that is Unreleased, and once it ships it is the released section. Scanning only Unreleased would
        // stop checking the moment the changes moved under a version heading.
        var breakingEntries = 0;
        foreach (var line in changelog)
        {
            if (!line.StartsWith("- **Breaking:**", StringComparison.Ordinal))
                continue;

            breakingEntries++;
            var link = Regex.Match(line, @"2\.0-migration\.md#(?<anchor>[a-z0-9-]+)\)");
            Assert.That(link.Success, Is.True,
                $"Breaking entry has no migration link: {line}");
            Assert.That(anchors.Contains(link.Groups["anchor"].Value), Is.True,
                $"Migration anchor '{link.Groups["anchor"].Value}' does not exist in 2.0-migration.md.");
        }

        Assert.Multiple(() =>
        {
            Assert.That(breakingEntries, Is.GreaterThan(0), "The changelog must list its breaking changes.");
            Assert.That(anchors, Is.Not.Empty, "The migration guide must have sections.");
        });
    }

    /// <summary>
    /// RFC 0012 versioning policy: the Unreleased section declares the next version, and the kind of change in it must
    /// justify that bump. Breaking changes need a major, additions a minor, fixes-only a patch.
    /// </summary>
    [Test]
    public void Unreleased_version_bump_matches_its_changes()
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var published = ReadSupportMetadata(root).Published;
        var (target, hasBreaking, hasAddition, hasChange) = ReadUnreleasedRelease(root);

        var actual = ClassifyBump(published, target);
        var required = hasBreaking ? "major" : hasAddition || hasChange ? "minor" : "patch";

        Assert.Multiple(() =>
        {
            Assert.That(actual, Is.EqualTo(required),
                $"Unreleased targets {target} from {published}, which is a {actual} bump, but the changes need a {required} bump. " +
                "Mark the breaking entry, or fix the target version.");
            Assert.That(target.Split('.')[2],
                Is.EqualTo(actual == "patch" ? (int.Parse(published.Split('.')[2], System.Globalization.CultureInfo.InvariantCulture) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : "0"),
                "A major or minor bump resets the patch component; a patch bump increments it.");
        });
    }

    /// <summary>
    /// RFC 0012: a public-API break cannot be silenced. Every package validation suppression must point at a migration
    /// note, and that note must exist.
    /// </summary>
    [Test]
    public void Compatibility_suppressions_name_a_migration_note()
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var suppressionFiles = Directory
            .EnumerateFiles(root, "CompatibilitySuppressions.xml", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                           !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToArray();

        // Suppressions exist only while a break is newer than the baseline. A 2.0.0 baseline has none, and that is a
        // valid state; when one appears it must still point at a migration note.

        foreach (var path in suppressionFiles)
        {
            var text = File.ReadAllText(path);
            var suppressions = Regex.Matches(text, "<Suppression>").Count;
            var migrationLinks = Regex.Matches(text, @"(?<file>[0-9]+\.[0-9]+-migration\.md)#(?<anchor>[a-z0-9-]+)");

            Assert.That(migrationLinks.Count, Is.GreaterThanOrEqualTo(suppressions),
                $"{Path.GetFileName(Path.GetDirectoryName(path))} has {suppressions} suppression(s) but only {migrationLinks.Count} migration reference(s). " +
                "Each suppression needs a comment naming the reason and the migration note.");

            foreach (Match link in migrationLinks)
            {
                var guidePath = Path.Combine(root, "docs-src", "docs", "releases", link.Groups["file"].Value);
                Assert.That(File.Exists(guidePath), Is.True, $"Migration guide '{link.Groups["file"].Value}' does not exist.");

                var anchors = File.ReadAllLines(guidePath)
                    .Where(line => line.StartsWith("## ", StringComparison.Ordinal))
                    .Select(line => Slug(line[3..]))
                    .ToHashSet(StringComparer.Ordinal);
                Assert.That(anchors.Contains(link.Groups["anchor"].Value), Is.True,
                    $"Suppression points at '{link.Groups["file"].Value}#{link.Groups["anchor"].Value}', which is not a heading in that guide.");
            }
        }
    }

    /// <summary>
    /// RFC 0012: the version is stated once. The package metadata properties must not drift from each other, and the
    /// assembly version stays fixed so a package upgrade never forces a binding redirect.
    /// </summary>
    [Test]
    public void Version_properties_agree_and_assembly_version_is_stable()
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var props = XDocument.Load(Path.Combine(root, "Directory.Build.props"));
        var version = props.Descendants("Version").Single().Value;
        var fileVersion = props.Descendants("FileVersion").Single().Value;
        var informational = props.Descendants("InformationalVersion").Single().Value;
        var assemblyVersion = props.Descendants("AssemblyVersion").Single().Value;

        Assert.Multiple(() =>
        {
            Assert.That(version, Does.Match(@"^[0-9]+\.[0-9]+\.[0-9]+([-.][0-9A-Za-z.-]+)?$"),
                "Version must be a semantic version.");
            Assert.That(fileVersion, Is.EqualTo($"{version.Split('-')[0]}.0"),
                "FileVersion must be Version plus the revision component.");
            Assert.That(informational, Is.EqualTo(version),
                "InformationalVersion must match Version.");
            Assert.That(assemblyVersion, Is.EqualTo("1.0.0.0"),
                "AssemblyVersion must stay 1.0.0.0 so package upgrades never need binding redirects.");
        });
    }

    /// <summary>RFC 0012 R3: a release comes from a matching tag and carries evidence, not just packages.</summary>
    [Test]
    public void Release_workflow_requires_a_matching_tag_and_publishes_evidence()
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "publish-nuget.yml"));

        Assert.Multiple(() =>
        {
            Assert.That(workflow, Does.Contain("tags: ['v*']"),
                "Publishing must be triggered by a version tag.");
            Assert.That(workflow, Does.Contain("does not match the repository version"),
                "The workflow must refuse a tag that does not match Directory.Build.props.");
            Assert.That(workflow, Does.Contain("dotnet test"),
                "A release must run the test suite before publishing.");
            Assert.That(workflow, Does.Contain("dotnet pack"),
                "A release must pack (which runs package validation).");
            Assert.That(workflow, Does.Contain("attest-build-provenance"),
                "Packages must carry a provenance attestation.");
            Assert.That(workflow, Does.Contain("sbom-tool generate"),
                "A release must generate an SBOM.");
            Assert.That(workflow, Does.Contain("gh release create"),
                "A release must create the GitHub Release with its evidence.");
            Assert.That(workflow, Does.Contain("-t:Rebuild"),
                "A release must verify the build is reproducible.");
            Assert.That(workflow, Does.Contain("--skip-duplicate"),
                "A partially failed publish must be safe to re-run.");
        });
    }

    /// <summary>RFC 0012 R5: code scanning runs in CI, not as a one-off manual review.</summary>
    [Test]
    public void Code_scanning_workflow_runs_CodeQL()
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var path = Path.Combine(root, ".github", "workflows", "codeql.yml");
        Assert.That(File.Exists(path), Is.True, "CodeQL must run from its own workflow.");

        var workflow = File.ReadAllText(path);
        Assert.Multiple(() =>
        {
            Assert.That(workflow, Does.Contain("github/codeql-action/init"));
            Assert.That(workflow, Does.Contain("languages: csharp"));
            Assert.That(workflow, Does.Contain("pull_request"));
            Assert.That(workflow, Does.Contain("schedule"));
            Assert.That(workflow, Does.Contain("security-events: write"));
        });
    }

    /// <summary>RFC 0012 R5/D2: the no-signing decision is stated, with what replaces it.</summary>
    [Test]
    public void Security_policy_records_the_signing_decision()
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var security = File.ReadAllText(Path.Combine(root, "SECURITY.md"));

        Assert.Multiple(() =>
        {
            Assert.That(security, Does.Contain("Release integrity"));
            Assert.That(security, Does.Contain("not author-signed"),
                "The signing decision must be explicit, not an omission.");
            Assert.That(security, Does.Contain("gh attestation verify"),
                "A consumer must be told how to verify a package.");
        });
    }

    private sealed record SupportMetadata(string Published, int CurrentMajor, int PreviousMajor, int WindowMonths);

    /// <summary>
    /// RFC 0012 R7: coverage floors live in one file, the two release-blocking workflows enforce them, and the page
    /// that publishes the numbers exists. A floor that exists only in a workflow comment is not a gate.
    /// </summary>
    [Test]
    public void Coverage_floors_are_declared_in_one_place_and_enforced_by_ci()
    {
        var root = TemplateTestSupport.FindRepoRoot();

        var checker = Path.Combine(root, "eng", "coverage", "check-coverage.py");
        var floorsFile = Path.Combine(root, "eng", "coverage", "coverage-floors.json");
        Assert.That(File.Exists(checker), Is.True, "eng/coverage/check-coverage.py is the coverage gate.");
        Assert.That(File.Exists(floorsFile), Is.True, "eng/coverage/coverage-floors.json declares the floors.");

        using var document = JsonDocument.Parse(File.ReadAllText(floorsFile));
        var floors = document.RootElement.GetProperty("lineRateFloors").EnumerateObject().ToArray();
        var names = floors.Select(entry => entry.Name).ToArray();
        var gated = new[]
        {
            "aggregate",
            "MyAgents.Core",
            "MyAgents.Runtime.Workers",
            "MyAgents.Runtime.Workers.Postgres",
        };

        Assert.Multiple(() =>
        {
            Assert.That(names, Is.EquivalentTo(gated),
                "the gate covers the D6 scope and nothing else: a wider scope needs its own floor and its own number.");
            foreach (var entry in floors)
            {
                var floor = entry.Value.GetDouble();
                Assert.That(floor, Is.GreaterThan(0).And.LessThanOrEqualTo(100),
                    $"{entry.Name} has an implausible floor of {floor}.");
            }
        });

        // What is measured lives in the test project, so two workflows cannot disagree about the scope.
        var project = File.ReadAllText(Path.Combine(root, "community", "tests", "MyAgents.Community.Tests", "MyAgents.Community.Tests.csproj"));
        Assert.Multiple(() =>
        {
            Assert.That(project, Does.Contain("CollectCoverage"), "the test project must configure collection.");
            foreach (var assembly in gated.Where(name => name != "aggregate"))
                Assert.That(project, Does.Contain(assembly), $"{assembly} must be in the measured scope.");
        });

        foreach (var workflow in new[] { "community-validation.yml", "publish-nuget.yml" })
        {
            var content = File.ReadAllText(Path.Combine(root, ".github", "workflows", workflow));
            Assert.Multiple(() =>
            {
                Assert.That(content, Does.Contain("check-coverage.py"), $"{workflow} must run the coverage gate.");
                Assert.That(content, Does.Contain("CollectCoverage=true"), $"{workflow} must collect coverage.");
            });
        }

        var page = Path.Combine(root, "docs-src", "docs", "performance", "coverage-gate.md");
        Assert.That(File.Exists(page), Is.True, "the published coverage numbers need a page.");
        var toc = File.ReadAllText(Path.Combine(root, "docs-src", "docs", "toc.yml"));
        Assert.That(toc, Does.Contain("performance/coverage-gate.md"), "the coverage page must be in the toc.");
    }

    private static SupportMetadata ReadSupportMetadata(string root)
    {
        var support = File.ReadAllText(Path.Combine(root, "SUPPORT.md"));
        var metadata = Regex.Match(
            support,
            @"<!--\s*myagents-support:\s*published=(?<published>[0-9]+\.[0-9]+\.[0-9]+);\s*current-major=(?<current>[0-9]+);\s*previous-major=(?<previous>[0-9]+);\s*window-months=(?<window>[0-9]+)\s*-->");
        Assert.That(metadata.Success, Is.True, "SUPPORT.md must keep the machine-readable `myagents-support` block.");
        return new SupportMetadata(
            metadata.Groups["published"].Value,
            int.Parse(metadata.Groups["current"].Value, System.Globalization.CultureInfo.InvariantCulture),
            int.Parse(metadata.Groups["previous"].Value, System.Globalization.CultureInfo.InvariantCulture),
            int.Parse(metadata.Groups["window"].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Reads the target version and which kinds of change the Unreleased section contains.</summary>
    private static (string Target, bool Breaking, bool Added, bool Changed) ReadUnreleasedRelease(string root)
    {
        var lines = File.ReadAllLines(Path.Combine(root, "CHANGELOG.md"));
        var start = Array.FindIndex(lines, line => line.StartsWith("## [Unreleased]", StringComparison.Ordinal));
        Assert.That(start, Is.GreaterThanOrEqualTo(0), "CHANGELOG.md must have an Unreleased section.");

        string? target = null;
        var breaking = false;
        var added = false;
        var changed = false;
        string? section = null;

        for (var i = start + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("## [", StringComparison.Ordinal))
                break;

            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                section = line[4..].Trim();
                continue;
            }

            if (target is null)
            {
                var match = Regex.Match(line, @"Targets \*\*(?<version>[0-9]+\.[0-9]+\.[0-9]+)\*\*");
                if (match.Success)
                    target = match.Groups["version"].Value;
            }

            if (!line.StartsWith("- ", StringComparison.Ordinal))
                continue;

            if (line.StartsWith("- **Breaking:**", StringComparison.Ordinal))
                breaking = true;
            if (string.Equals(section, "Added", StringComparison.Ordinal))
                added = true;
            if (string.Equals(section, "Changed", StringComparison.Ordinal))
                changed = true;
        }

        Assert.That(target, Is.Not.Null, "The Unreleased section must state its target version as `Targets **X.Y.Z**`.");
        return (target!, breaking, added, changed);
    }

    /// <summary>
    /// RFC 0018: the declared target version must justify the measured public API delta.
    /// </summary>
    /// <remarks>
    /// The sibling policy test reads the changelog sections, so a release that adds public surface and writes no entry
    /// looked identical to one that changed nothing — which is exactly how two additive changes reached main while
    /// [Unreleased] still declared a patch. This compares artifacts: the approved baselines at the published tag against
    /// the approved baselines now, independent of anything a person remembered to write.
    /// </remarks>
    [Test]
    public void Public_api_delta_since_the_published_release_requires_a_matching_version_bump()
    {
        var root = TemplateTestSupport.FindRepoRoot();
        var published = ReadPublishedVersion(root);
        var (target, _, _, _) = ReadUnreleasedRelease(root);
        var hasEntries = UnreleasedHasEntries(root);

        var baselineDirectory = Path.Combine(root, "community", "tests", "MyAgents.Community.Tests", "Baselines");
        var baselines = Directory.GetFiles(baselineDirectory, "*.approved.txt")
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.That(baselines, Is.Not.Empty, "The API baselines the gate compares were not found.");

        var added = new List<string>();
        var removed = new List<string>();
        foreach (var baseline in baselines)
        {
            var name = Path.GetFileName(baseline);
            var relative = $"community/tests/MyAgents.Community.Tests/Baselines/{name}";
            var released = ReadBaselineAtTag(root, $"v{published}", relative);
            if (released is null)
            {
                SkipOrFail(
                    $"Cannot read {relative} at tag v{published}, so the API delta since the published release cannot be " +
                    "measured. Check out with full history (`fetch-depth: 0`); a shallow clone would turn this gate into a " +
                    "no-op, which is the failure this check exists to prevent.");
                return;
            }

            var delta = ApiSurfaceVersionGate.Compare(released, File.ReadAllLines(baseline));
            added.AddRange(delta.Added.Select(line => $"{name}: {line}"));
            removed.AddRange(delta.Removed.Select(line => $"{name}: {line}"));
        }

        var failure = ApiSurfaceVersionGate.Verify(
            published, target, new ApiSurfaceDelta(added, removed), hasEntries);
        Assert.That(failure, Is.Null, failure);
    }

    /// <summary>
    /// Skips locally but fails under GitHub Actions: a version gate that quietly opts out in CI would reproduce the
    /// blind spot it is meant to close.
    /// </summary>
    private static void SkipOrFail(string reason)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase))
            Assert.Fail(reason);

        Assert.Ignore(reason);
    }

    private static string ReadPublishedVersion(string root)
    {
        var support = File.ReadAllText(Path.Combine(root, "SUPPORT.md"));
        var match = Regex.Match(support, @"myagents-support:\s*published=(?<published>[0-9]+\.[0-9]+\.[0-9]+)");
        Assert.That(match.Success, Is.True, "SUPPORT.md must keep the `myagents-support` metadata block.");
        return match.Groups["published"].Value;
    }

    /// <summary>Whether the <c>[Unreleased]</c> section carries at least one entry.</summary>
    private static bool UnreleasedHasEntries(string root)
    {
        var lines = File.ReadAllLines(Path.Combine(root, "CHANGELOG.md"));
        var start = Array.FindIndex(lines, line => line.StartsWith("## [Unreleased]", StringComparison.Ordinal));
        Assert.That(start, Is.GreaterThanOrEqualTo(0), "CHANGELOG.md must have an Unreleased section.");

        for (var i = start + 1; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("## [", StringComparison.Ordinal))
                break;
            if (lines[i].StartsWith("- ", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>Reads a baseline as it existed at a release tag, or <see langword="null"/> when git cannot resolve it.</summary>
    private static string[]? ReadBaselineAtTag(string root, string tag, string relativePath)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("show");
        startInfo.ArgumentList.Add($"{tag}:{relativePath}");

        using var process = Process.Start(startInfo);
        if (process is null)
            return null;

        var output = process.StandardOutput.ReadToEnd();
        _ = process.StandardError.ReadToEnd();
        process.WaitForExit();

        return process.ExitCode == 0
            ? output.Split('\n').Select(static line => line.TrimEnd('\r')).ToArray()
            : null;
    }

    private static string ClassifyBump(string published, string target)
    {
        var from = published.Split('.').Select(part => int.Parse(part, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var to = target.Split('.').Select(part => int.Parse(part, System.Globalization.CultureInfo.InvariantCulture)).ToArray();

        Assert.That(CompareVersions(to, from), Is.GreaterThan(0),
            $"The target version {target} must be greater than the published {published}.");
        if (to[0] != from[0])
            return "major";
        return to[1] != from[1] ? "minor" : "patch";
    }

    private static int CompareVersions(int[] left, int[] right)
    {
        for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            if (left[i] != right[i])
                return left[i].CompareTo(right[i]);
        }

        return left.Length.CompareTo(right.Length);
    }

    /// <summary>GitHub heading slug for the restricted heading text used by the migration guide.</summary>
    private static string Slug(string heading)
    {
        var lowered = heading.Trim().ToLowerInvariant();
        var kept = new string(lowered.Where(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-').ToArray());
        return string.Join('-', kept.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static List<(string Name, string Version)> ReadTemplatePackageReferences() =>
        Regex.Matches(
                File.ReadAllText(Path.Combine(TemplateTestSupport.TemplateDirectory, "MyAgentsApp.csproj")),
                @"<PackageReference\s+Include=""(?<name>[^""]+)""\s+Version=""(?<version>[^""]+)""\s*/>",
                RegexOptions.CultureInvariant)
            .Select(m => (m.Groups["name"].Value, m.Groups["version"].Value))
            .ToList();

    private static List<string> ReferencedAssemblyNames(string assemblyPath)
    {
        using var stream = File.OpenRead(assemblyPath);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return metadata.AssemblyReferences
            .Select(h => metadata.GetString(metadata.GetAssemblyReference(h).Name))
            .ToList();
    }
}
