using Selvage;

namespace MyAgents.Tests.Verification;

public static class FanInContract
{
    // AgentRunStatus: Queued=0, Leased=1, WaitingForInput=2, RetryScheduled=3,
    // Succeeded=4, Failed=5, Cancelled=6, DeadlineExceeded=7.
    [Verify]
    public static bool IsTerminal(int status)
    {
        Spec.Requires(status >= 0 && status <= 7);
        Spec.Ensures((bool result) => result == (status >= 4));
        return status >= 4;
    }
}