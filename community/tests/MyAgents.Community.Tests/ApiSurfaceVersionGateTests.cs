using MyAgents.Community.Tests;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

/// <summary>
/// RFC 0018: the declared target version must justify the measured public API delta. These are the unit cases for the
/// comparison itself; <c>RepositoryHygieneTests</c> runs the same gate against the real baselines and git history.
/// </summary>
[TestFixture]
public sealed class ApiSurfaceVersionGateTests
{
    private static readonly string[] Released =
    [
        "TYPE class Example.Agent",
        "  PROP string Name { get; }",
        "  METHOD void Run()",
    ];

    [Test]
    public void An_unchanged_surface_needs_only_a_patch()
    {
        var delta = ApiSurfaceVersionGate.Compare(Released, Released);

        Assert.Multiple(() =>
        {
            Assert.That(delta.RequiredBump, Is.EqualTo(BumpKind.Patch));
            Assert.That(delta.Added, Is.Empty);
            Assert.That(delta.Removed, Is.Empty);
            Assert.That(ApiSurfaceVersionGate.Verify("2.1.0", "2.1.1", delta), Is.Null);
        });
    }

    [Test]
    public void An_added_member_needs_a_minor_and_a_patch_target_is_rejected()
    {
        var current = Released.Append("  PROP int Count { get; }").ToArray();

        var delta = ApiSurfaceVersionGate.Compare(Released, current);
        var failure = ApiSurfaceVersionGate.Verify("2.1.0", "2.1.1", delta);

        Assert.Multiple(() =>
        {
            Assert.That(delta.RequiredBump, Is.EqualTo(BumpKind.Minor));
            Assert.That(delta.Added, Has.Count.EqualTo(1));
            Assert.That(failure, Is.Not.Null);
            Assert.That(failure, Does.Contain("2.1.1").And.Contain("minor"));
            Assert.That(ApiSurfaceVersionGate.Verify("2.1.0", "2.2.0", delta), Is.Null);
        });
    }

    [Test]
    public void A_removed_member_needs_a_major_and_a_minor_target_is_rejected()
    {
        var current = new[] { Released[0], Released[2] };

        var delta = ApiSurfaceVersionGate.Compare(Released, current);
        var failure = ApiSurfaceVersionGate.Verify("2.1.0", "2.2.0", delta);

        Assert.Multiple(() =>
        {
            Assert.That(delta.RequiredBump, Is.EqualTo(BumpKind.Major));
            Assert.That(failure, Does.Contain("major"));
            Assert.That(ApiSurfaceVersionGate.Verify("2.1.0", "3.0.0", delta), Is.Null);
        });
    }

    [Test]
    public void A_resigned_member_counts_as_a_removal_and_needs_a_major()
    {
        var current = new[] { Released[0], "  PROP string Name { get; init; }", Released[2] };

        var delta = ApiSurfaceVersionGate.Compare(Released, current);

        Assert.Multiple(() =>
        {
            Assert.That(delta.RequiredBump, Is.EqualTo(BumpKind.Major),
                "A re-signed member appears as one removal plus one addition; the removal decides the bump.");
            Assert.That(delta.Added, Has.Count.EqualTo(1));
            Assert.That(delta.Removed, Has.Count.EqualTo(1));
        });
    }

    [TestCase("2.1.0", TestName = "Target_equal_to_the_published_version_is_rejected")]
    [TestCase("2.0.5", TestName = "Target_below_the_published_version_is_rejected")]
    public void A_target_that_does_not_move_forward_is_rejected(string target)
    {
        var delta = ApiSurfaceVersionGate.Compare(Released, Released);

        var failure = ApiSurfaceVersionGate.Verify("2.1.0", target, delta);

        Assert.That(failure, Is.Not.Null);
        Assert.That(failure, Does.Contain("2.1.0"));
    }

    [Test]
    public void Surface_growth_without_a_changelog_entry_is_rejected()
    {
        var current = Released.Append("  PROP int Count { get; }").ToArray();
        var delta = ApiSurfaceVersionGate.Compare(Released, current);

        var failure = ApiSurfaceVersionGate.Verify("2.1.0", "2.2.0", delta, hasChangelogEntries: false);

        Assert.That(failure, Is.Not.Null);
        Assert.That(failure, Does.Contain("entry"));
        Assert.That(ApiSurfaceVersionGate.Verify("2.1.0", "2.2.0", delta, hasChangelogEntries: true), Is.Null);
    }

    [Test]
    public void An_empty_unreleased_section_is_allowed_until_the_surface_changes()
    {
        var delta = ApiSurfaceVersionGate.Compare(Released, Released);

        Assert.That(ApiSurfaceVersionGate.Verify("2.2.0", "2.2.1", delta, hasChangelogEntries: false), Is.Null,
            "Immediately after a release [Unreleased] declares the next patch and has no entries; that state must build.");
    }

    [Test]
    public void Comments_and_blank_lines_do_not_count_as_surface()
    {
        var released = new[] { "TYPE class Example.Agent", "", "# a comment", "  METHOD void Run()" };
        var current = new[] { "TYPE class Example.Agent", "  METHOD void Run()" };

        var delta = ApiSurfaceVersionGate.Compare(released, current);

        Assert.That(delta.RequiredBump, Is.EqualTo(BumpKind.Patch));
    }
}
