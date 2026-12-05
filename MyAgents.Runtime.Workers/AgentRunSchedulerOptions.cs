namespace MyAgents.Runtime.Workers;

/// <summary>Configuration options for <see cref="AgentRunSchedulerService"/>.</summary>
public sealed class AgentRunSchedulerOptions
{
    /// <summary>Interval between schedule store polls. Defaults to 15 seconds.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Window within which a due occurrence is still considered on-time under
    /// <see cref="MyAgents.Core.Execution.MissedOccurrencePolicy.Skip"/>. Defaults to 1 minute.
    /// </summary>
    public TimeSpan GraceWindow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Maximum number of missed occurrences submitted per schedule in a single tick under
    /// <see cref="MyAgents.Core.Execution.MissedOccurrencePolicy.CatchUpAll"/>. Defaults to 10.
    /// </summary>
    public int MaxCatchUpOccurrences { get; set; } = 10;

    /// <summary>Validates option values.</summary>
    public void Validate()
    {
        if (PollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(PollInterval), "PollInterval must be positive.");
        if (GraceWindow < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(GraceWindow), "GraceWindow cannot be negative.");
        if (MaxCatchUpOccurrences < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxCatchUpOccurrences), "MaxCatchUpOccurrences must be at least 1.");
    }
}
