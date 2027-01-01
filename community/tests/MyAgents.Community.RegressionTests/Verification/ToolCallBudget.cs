using Selvage;

namespace MyAgents.Tests.Verification;

public static class ToolCallBudget
{
    [Verify]
    public static bool Exceeds(int currentToolCalls, int upcomingCalls, int maxCalls)
    {
        Spec.Requires(currentToolCalls >= 0 && upcomingCalls >= 0 && maxCalls > 0);
        Spec.Ensures((bool result) =>
            result == ((long)currentToolCalls + upcomingCalls > maxCalls));
        return (long)currentToolCalls + upcomingCalls > maxCalls;
    }
}