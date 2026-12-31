using Selvage;

namespace MyAgents.Tests.Verification;

public static class SchedulerWatermarkContract
{
    [Verify]
    public static long LastTriggeredAfterTick(long previous, long occurrence, bool fired)
    {
        Spec.Requires(previous >= -1);
        Spec.Requires(occurrence >= 0);
        Spec.Ensures((long result) => result == (fired ? occurrence : previous));
        return fired ? occurrence : previous;
    }
}