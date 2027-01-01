using Selvage;

namespace MyAgents.Tests.Verification;

public static class HandoffContract
{
    [Verify]
    public static bool CanSelectNext(int completed, int maxHops, bool stop)
    {
        Spec.Requires(completed >= 1 && maxHops >= 1 && completed <= maxHops);
        Spec.Ensures((bool result) => result == (!stop && completed < maxHops));
        return !stop && completed < maxHops;
    }

    [Verify]
    public static int CountCompletedHop(int completed, int maxHops)
    {
        Spec.Requires(completed >= 0 && completed < maxHops);
        Spec.Ensures((int result) => result > completed && result <= maxHops);
        return completed + 1;
    }
}