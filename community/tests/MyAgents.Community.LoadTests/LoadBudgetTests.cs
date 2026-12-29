using NUnit.Framework;

namespace MyAgents.Community.LoadTests;

[TestFixture]
public sealed class LoadBudgetTests
{
    [Test]
    public void Deep_claim_sanity_bound_uses_the_floor_plus_shallow_headroom()
    {
        var bound = LoadBudgets.DeepClaimSanityBoundMs(3.415);

        Assert.Multiple(() =>
        {
            Assert.That(bound, Is.EqualTo(8.415).Within(0.000_001));
            Assert.That(5.2697, Is.LessThan(bound));
        });
    }

    [Test]
    public void Deep_claim_sanity_bound_keeps_an_absolute_floor_on_fast_hosts()
    {
        var bound = LoadBudgets.DeepClaimSanityBoundMs(0.5);

        Assert.Multiple(() =>
        {
            Assert.That(bound, Is.EqualTo(5.5).Within(0.000_001));
            Assert.That(6.0, Is.GreaterThan(bound));
        });
    }

    [Test]
    public void Deep_claim_sanity_bound_scales_with_a_uniformly_slower_host()
    {
        var bound = LoadBudgets.DeepClaimSanityBoundMs(10.0);

        Assert.Multiple(() =>
        {
            Assert.That(bound, Is.EqualTo(15.0).Within(0.000_001));
            Assert.That(12.0, Is.LessThan(bound));
        });
    }
}