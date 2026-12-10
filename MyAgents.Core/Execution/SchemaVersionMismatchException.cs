namespace MyAgents.Core.Execution;

/// <summary>
/// Thrown at startup when the durable schema in a database does not match what this build can read, so a node refuses
/// to run against a database it could corrupt (RFC 0012 R2).
/// </summary>
/// <remarks>
/// The two cases are: the database was migrated by a newer node (<see cref="DatabaseVersion"/> is greater than
/// <see cref="CurrentVersion"/>), or the database predates this build's minimum readable version.
/// </remarks>
public sealed class SchemaVersionMismatchException : InvalidOperationException
{
    /// <summary>Creates the exception for a component whose stored schema version is not supported.</summary>
    public SchemaVersionMismatchException(
        string component,
        int databaseVersion,
        int currentVersion,
        int minimumCompatibleVersion)
        : base(BuildMessage(component, databaseVersion, currentVersion, minimumCompatibleVersion))
    {
        Component = component;
        DatabaseVersion = databaseVersion;
        CurrentVersion = currentVersion;
        MinimumCompatibleVersion = minimumCompatibleVersion;
    }

    /// <summary>The schema component, for example <c>runs</c> or <c>schedules</c>.</summary>
    public string Component { get; }

    /// <summary>The version recorded in the database.</summary>
    public int DatabaseVersion { get; }

    /// <summary>The version this build writes and understands.</summary>
    public int CurrentVersion { get; }

    /// <summary>The oldest database version this build can read.</summary>
    public int MinimumCompatibleVersion { get; }

    private static string BuildMessage(string component, int databaseVersion, int currentVersion, int minimumCompatibleVersion)
        => databaseVersion > currentVersion
            ? $"The '{component}' schema in this database is at version {databaseVersion}, but this build supports version " +
              $"{currentVersion}. The database was migrated by newer MyAgents packages. Upgrade every node to a version that " +
              $"supports schema {databaseVersion}, or restore the database from a backup taken before the newer nodes ran. " +
              "Mixed-version clusters are not supported."
            : $"The '{component}' schema in this database is at version {databaseVersion}, which is older than the minimum " +
              $"version {minimumCompatibleVersion} this build can read. Start a node that migrates the schema first, then " +
              "start this one. Mixed-version clusters are not supported.";
}
