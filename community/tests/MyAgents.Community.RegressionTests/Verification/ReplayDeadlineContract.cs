using Selvage;

namespace MyAgents.Tests.Verification;

public static class ReplayDeadlineContract
{
    [Verify]
    public static bool CanRebase(long windowTicks, long replayTicks, long maxTicks)
    {
        Spec.Requires(maxTicks > 0);
        Spec.Requires(replayTicks >= 0 && replayTicks <= maxTicks);
        Spec.Ensures((bool result) => result == (windowTicks > 0 && windowTicks <= maxTicks - replayTicks));
        return windowTicks > 0 && windowTicks <= maxTicks - replayTicks;
    }
}