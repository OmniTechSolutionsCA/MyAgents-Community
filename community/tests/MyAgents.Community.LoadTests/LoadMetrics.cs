using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MyAgents.Community.LoadTests;

/// <summary>
/// Latency samples for one load run, plus the invariants the run asserts. Percentiles are computed from the samples
/// of that run only, so the numbers published with a release belong to the configuration described beside them.
/// </summary>
internal sealed class LoadMetrics
{
    private readonly ConcurrentQueue<double> _submitMs = new();
    private readonly ConcurrentQueue<double> _claimMs = new();
    private readonly ConcurrentQueue<double> _idlePollMs = new();
    private readonly ConcurrentQueue<double> _completeMs = new();
    private readonly ConcurrentQueue<double> _pageMs = new();
    private long _failures;
    private long _peakLeasedInOneScope;

    public void RecordSubmit(TimeSpan elapsed) => _submitMs.Enqueue(elapsed.TotalMilliseconds);

    public void RecordClaim(TimeSpan elapsed) => _claimMs.Enqueue(elapsed.TotalMilliseconds);

    /// <summary>A poll that found nothing: idle cost, which a busy queue never pays but an idle cluster always does.</summary>
    public void RecordIdlePoll(TimeSpan elapsed) => _idlePollMs.Enqueue(elapsed.TotalMilliseconds);

    public void RecordComplete(TimeSpan elapsed) => _completeMs.Enqueue(elapsed.TotalMilliseconds);

    public void RecordPage(TimeSpan elapsed) => _pageMs.Enqueue(elapsed.TotalMilliseconds);

    public void RecordFailure() => Interlocked.Increment(ref _failures);

    public long Failures => Interlocked.Read(ref _failures);

    /// <summary>Remembers the largest leased count seen for a single scope while the scenario ran.</summary>
    public void ObserveLeased(int leasedInOneScope)
    {
        var current = Interlocked.Read(ref _peakLeasedInOneScope);
        while (leasedInOneScope > current)
        {
            var seen = Interlocked.CompareExchange(ref _peakLeasedInOneScope, leasedInOneScope, current);
            if (seen == current)
                return;

            current = seen;
        }
    }

    public long PeakLeasedInOneScope => Interlocked.Read(ref _peakLeasedInOneScope);

    public Percentiles Submit => Percentiles.Of(_submitMs);
    public Percentiles Claim => Percentiles.Of(_claimMs);
    public Percentiles IdlePoll => Percentiles.Of(_idlePollMs);
    public Percentiles Complete => Percentiles.Of(_completeMs);
    public Percentiles Page => Percentiles.Of(_pageMs);

    /// <summary>Writes the run's numbers as JSON for the CI artifact and the published page.</summary>
    public string WriteJson(string path, IReadOnlyDictionary<string, object?> scenario)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var payload = new Dictionary<string, object?>(scenario)
        {
            ["submit"] = Submit,
            ["claim"] = Claim,
            ["idlePoll"] = IdlePoll,
            ["complete"] = Complete,
            ["page"] = Page,
            ["peakLeasedInOneScope"] = PeakLeasedInOneScope,
            ["failures"] = Failures,
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
        return path;
    }

    public string Describe(string name) => new StringBuilder()
        .Append(name)
        .Append(": submit ").Append(Submit)
        .Append(", claim ").Append(Claim)
        .Append(", idle poll ").Append(IdlePoll)
        .Append(", complete ").Append(Complete)
        .Append(", page ").Append(Page)
        .Append(", peak leased per scope ").Append(PeakLeasedInOneScope)
        .Append(", failures ").Append(Failures)
        .ToString();
}

/// <summary>Latency distribution of one operation, in milliseconds.</summary>
internal sealed record Percentiles(int Count, double P50, double P95, double P99, double Max)
{
    public static Percentiles Of(ConcurrentQueue<double> samples)
    {
        if (samples.IsEmpty)
            return new Percentiles(0, 0, 0, 0, 0);

        var values = samples.ToArray();
        Array.Sort(values);
        return new Percentiles(
            values.Length,
            At(values, 0.50),
            At(values, 0.95),
            At(values, 0.99),
            values[^1]);
    }

    private static double At(double[] sorted, double quantile)
    {
        var index = (int)Math.Ceiling(quantile * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    public override string ToString() => string.Create(
        CultureInfo.InvariantCulture,
        $"n={Count} p50={P50:F2}ms p95={P95:F2}ms p99={P99:F2}ms max={Max:F2}ms");
}
