using Selvage;

namespace MyAgents.Tests.Verification;

public static class TerminationContract
{
    [Verify]
    public static int BeginRun(int consumed, bool reset)
    {
        Spec.Requires(consumed >= 0);
        Spec.Ensures((int result) => result == (reset ? 0 : consumed));
        return reset ? 0 : consumed;
    }

    [Verify]
    public static int Accumulate(int consumed, int turnTokens)
    {
        Spec.Requires(consumed >= 0 && turnTokens >= 0 && consumed <= int.MaxValue - turnTokens);
        Spec.Ensures((int result) => result == consumed + turnTokens && result >= consumed);
        return consumed + turnTokens;
    }

    [Verify]
    public static bool ShouldTerminate(int consumed, int maxTokens)
    {
        Spec.Requires(consumed >= 0 && maxTokens > 0);
        Spec.Ensures((bool result) => result == (consumed >= maxTokens));
        return consumed >= maxTokens;
    }
}