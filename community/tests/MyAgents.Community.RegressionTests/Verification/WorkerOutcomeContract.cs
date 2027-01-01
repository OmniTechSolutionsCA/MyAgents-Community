using Selvage;

namespace MyAgents.Tests.Verification;

public static class WorkerOutcomeContract
{
    [Verify]
    public static bool ShouldEmitCompleted(bool committed, bool resultingSucceeded)
    {
        Spec.Ensures((bool result) => result == (committed && resultingSucceeded));
        return committed && resultingSucceeded;
    }

    [Verify]
    public static bool ShouldEmitWaiting(bool committed, bool resultingWaiting)
    {
        Spec.Ensures((bool result) => result == (committed && resultingWaiting));
        return committed && resultingWaiting;
    }

    [Verify]
    public static bool ShouldEmitFailed(bool committed, bool terminalFailure)
    {
        Spec.Ensures((bool result) => result == (committed && terminalFailure));
        return committed && terminalFailure;
    }

    [Verify]
    public static bool ShouldEmitRetried(bool committed, bool retryScheduled)
    {
        Spec.Ensures((bool result) => result == (committed && retryScheduled));
        return committed && retryScheduled;
    }
}