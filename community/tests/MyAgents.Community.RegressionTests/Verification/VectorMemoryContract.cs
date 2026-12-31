using Selvage;

namespace MyAgents.Tests.Verification;

public static class VectorMemoryContract
{
    private const long Base = 1_000_000;
    private const long MaxLeft = 1_000_000_000_000;

    [Verify]
    public static bool EncodingIsInjective(long left1, long right1, long left2, long right2)
    {
        Spec.Requires(left1 >= 0 && left1 <= MaxLeft && left2 >= 0 && left2 <= MaxLeft);
        Spec.Requires(right1 >= 0 && right1 < Base && right2 >= 0 && right2 < Base);
        Spec.Ensures((bool result) => result == (left1 == left2 && right1 == right2));
        return left1 * Base + right1 == left2 * Base + right2;
    }

    [Verify]
    public static int CommittedCount(int validEntries, int totalEntries, bool allValid)
    {
        Spec.Requires(validEntries >= 0 && totalEntries >= validEntries);
        Spec.Ensures((int result) => result == (allValid ? totalEntries : 0));
        return allValid ? totalEntries : 0;
    }

    [Verify]
    public static bool ShouldNotify(bool allValid, bool entryValid)
    {
        Spec.Ensures((bool result) => result == (allValid && entryValid));
        return allValid && entryValid;
    }
}