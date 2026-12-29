namespace MyAgents.Community.LoadTests;

/// <summary>
/// Every threshold the load and soak suites gate on, in one place. Raising a ceiling is a reviewed change to this
/// file, not a rerun until the numbers look better (RFC 0012 R6).
/// </summary>
internal static class LoadBudgets
{
    /// <summary>Scopes in the load scenario: multi-tenancy is exercised, not one hot queue.</summary>
    public static int Scopes => ReadInt("MYAGENTS_LOAD_SCOPES", 50);

    /// <summary>Runs submitted per scope in the load scenario.</summary>
    public static int RunsPerScope => ReadInt("MYAGENTS_LOAD_RUNS_PER_SCOPE", 200);

    /// <summary>Concurrent handler executions per worker host (RFC 0012 R6).</summary>
    public const int MaxConcurrentRuns = 8;

    /// <summary>Leased runs allowed per scope; the load run asserts this is never exceeded.</summary>
    public const int MaxLeasedRunsPerScope = 4;

    /// <summary>
    /// Soak duration. Five minutes is the release gate; a longer window is available on demand
    /// (<c>workflow_dispatch</c> with <c>MYAGENTS_SOAK_MINUTES=30</c>) when a leak is suspected.
    /// </summary>
    public static TimeSpan SoakDuration =>
        TimeSpan.FromMinutes(ReadInt("MYAGENTS_SOAK_MINUTES", 5));

    /// <summary>Runs submitted per second during the soak.</summary>
    public static int SoakRunsPerSecond => ReadInt("MYAGENTS_SOAK_RUNS_PER_SECOND", 20);

    /// <summary>
    /// Absolute latency ceilings are sanity bounds, not the gate. On a two-core CI runner with PostgreSQL in a
    /// container and eight concurrent workers, CPU oversubscription dominates the tail: on 2026-12-10 ubuntu-latest
    /// measured claim p95 277 ms for code that measured 43 ms on a four-core development machine, at the same
    /// throughput. The gate is the throughput floor, the depth ratio and the tail ratio, which are hardware
    /// independent; these bounds only catch a pathologically slow implementation.
    /// </summary>
    public static TimeSpan SubmitP95 => TimeSpan.FromMilliseconds(ReadInt("MYAGENTS_SUBMIT_P95_MS", 150));

    /// <summary>Pathology bound for a successful claim; see <see cref="SubmitP95"/>.</summary>
    public static TimeSpan ClaimP95 => TimeSpan.FromMilliseconds(ReadInt("MYAGENTS_CLAIM_P95_MS", 1_000));

    /// <summary>
    /// Throughput floor for the load scenario. This is the hardware-sensitive gate that matters: a queue-scanning
    /// claim or a fattened hot path loses throughput long before a fixed millisecond budget notices.
    /// </summary>
    public static double MinRunsPerSecond => ReadInt("MYAGENTS_MIN_RUNS_PER_SECOND", 40);

    /// <summary>
    /// p95 must not exceed this multiple of p50 for claims and completions. A convoy, a leaked lock or a growing tail
    /// inflates the ratio on any machine, which a ceiling calibrated for one machine cannot see.
    /// </summary>
    public const double TailRatio = 25.0;

    /// <summary>
    /// Cost of a poll that finds no work on an <em>idle</em> deployment: no workers competing for CPU, so an absolute
    /// bound is meaningful. An idle queue must not scan anything.
    /// </summary>
    public static TimeSpan IdlePollP95 => TimeSpan.FromMilliseconds(ReadInt("MYAGENTS_IDLE_POLL_P95_MS", 100));

    public static TimeSpan CompleteP95 => TimeSpan.FromMilliseconds(ReadInt("MYAGENTS_COMPLETE_P95_MS", 250));

    public static TimeSpan ControlPlanePageP95 => TimeSpan.FromMilliseconds(ReadInt("MYAGENTS_PAGE_P95_MS", 500));

    /// <summary>
    /// A claim must not get more expensive as the backlog grows. The suite measures the same operation at two queue
    /// depths in one run; a path that scans or sorts the queue fails on this ratio before any latency ceiling.
    /// </summary>
    public const double ClaimDepthRatio = 3.0;

    /// <summary>Depth of the shallow probe queue.</summary>
    public const int ClaimDepthLow = 200;

    /// <summary>Depth of the deep probe queue: ten times the shallow one, so a linear path is obvious.</summary>
    public const int ClaimDepthHigh = 2_000;

    /// <summary>
    /// Absolute floor for the deep-claim sanity bound. The bound is the greater of this floor and the shallow median
    /// plus <see cref="ClaimDepthHeadroom"/>, so a slow host is not failed for being uniformly slow while a path that
    /// adds round trips is still caught.
    /// </summary>
    public static TimeSpan ClaimDepthP50Floor =>
        TimeSpan.FromMilliseconds(ReadInt("MYAGENTS_CLAIM_DEPTH_P50_FLOOR_MS", 5));

    /// <summary>Additive headroom over the shallow median for the deep-claim sanity bound.</summary>
    public static TimeSpan ClaimDepthHeadroom =>
        TimeSpan.FromMilliseconds(ReadInt("MYAGENTS_CLAIM_DEPTH_HEADROOM_MS", 5));

    /// <summary>
    /// Host-relative sanity bound for a deep claim. The depth ratio remains the hardware-independent gate; this bound
    /// only catches a pathologically slow deep claim without treating uniform host slowness as a regression.
    /// </summary>
    public static double DeepClaimSanityBoundMs(double shallowMedianMs) =>
        Math.Max(ClaimDepthP50Floor.TotalMilliseconds, shallowMedianMs + ClaimDepthHeadroom.TotalMilliseconds);

    /// <summary>Managed heap growth allowed in the second half of a soak over the first half.</summary>
    public const double SoakHeapGrowthFactor = 2.0;

    /// <summary>Absolute heap headroom added to the soak allowance, so noise on a small heap does not fail it.</summary>
    public const long SoakHeapHeadroomBytes = 64L * 1024 * 1024;

    private static int ReadInt(string name, int fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, out var value) && value > 0 ? value : fallback;
    }
}
