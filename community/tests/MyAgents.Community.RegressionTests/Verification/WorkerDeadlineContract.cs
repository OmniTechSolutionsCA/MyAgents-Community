using Selvage;

namespace MyAgents.Tests.Verification;

public static class WorkerDeadlineContract
{
    [Verify]
    public static long TimerDelay(long remainingTicks, long maxTicks)
    {
        Spec.Requires(maxTicks > 0);
        Spec.Ensures((long result) => result == (remainingTicks <= 0
            ? 0
            : remainingTicks < maxTicks ? remainingTicks : maxTicks));

        if (remainingTicks <= 0)
            return 0;

        return remainingTicks < maxTicks ? remainingTicks : maxTicks;
    }
}