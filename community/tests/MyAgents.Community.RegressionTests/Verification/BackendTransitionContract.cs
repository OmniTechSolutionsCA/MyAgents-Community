using Selvage;

namespace MyAgents.Tests.Verification;

public static class BackendTransitionContract
{
    [Verify]
    public static bool CanApplyWithinHorizon(long now, long delay, long horizon)
    {
        Spec.Requires(now >= 0 && delay >= 0 && horizon >= now);
        Spec.Ensures((bool result) => result == (delay <= horizon - now));
        return delay <= horizon - now;
    }

    [Verify]
    public static int NextAttempt(int attempt, bool accepted)
    {
        Spec.Requires(attempt >= 0 && attempt < int.MaxValue);
        Spec.Ensures((int result) => result == (accepted ? attempt + 1 : attempt));
        return accepted ? attempt + 1 : attempt;
    }

    [Verify]
    public static int NextFailureCount(int failureCount, bool accepted)
    {
        Spec.Requires(failureCount >= 0 && failureCount < int.MaxValue);
        Spec.Ensures((int result) => result == (accepted ? failureCount + 1 : failureCount));
        return accepted ? failureCount + 1 : failureCount;
    }
}