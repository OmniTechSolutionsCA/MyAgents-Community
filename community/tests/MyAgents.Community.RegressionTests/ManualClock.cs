namespace MyAgents.Tests;

/// <summary>A clock the test moves forward by hand, so lease, schedule and due-time behaviour is deterministic.</summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public void Set(DateTimeOffset now) => _now = now;

    public void Advance(TimeSpan by) => _now = _now + by;

    public override DateTimeOffset GetUtcNow() => _now;
}
