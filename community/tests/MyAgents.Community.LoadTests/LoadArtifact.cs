using NUnit.Framework;

namespace MyAgents.Community.LoadTests;

/// <summary>Writes each run's numbers where CI collects them, so a published figure can be traced to an artifact.</summary>
internal static class LoadArtifact
{
    /// <summary>Directory for the JSON reports: <c>MYAGENTS_LOAD_ARTIFACT_DIR</c>, else <c>load-artifacts</c> beside the test assembly.</summary>
    public static string Directory => Environment.GetEnvironmentVariable("MYAGENTS_LOAD_ARTIFACT_DIR")
        ?? Path.Combine(TestContext.CurrentContext.WorkDirectory, "load-artifacts");

    public static string Write(
        string name,
        LoadMetrics metrics,
        IReadOnlyDictionary<string, object?> scenario)
    {
        var path = Path.Combine(
            Directory,
            $"{name}-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}.json");
        return metrics.WriteJson(path, scenario);
    }
}
