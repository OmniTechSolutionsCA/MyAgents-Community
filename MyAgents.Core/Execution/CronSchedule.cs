using System.Globalization;

namespace MyAgents.Core.Execution;

/// <summary>
/// Zero-dependency, NativeAOT-safe 5-field UTC cron expression parser and evaluator
/// (<c>minute hour day-of-month month day-of-week</c>).
/// </summary>
public sealed class CronSchedule
{
    private readonly ulong _minutes;
    private readonly uint _hours;
    private readonly uint _daysOfMonth;
    private readonly uint _months;
    private readonly uint _daysOfWeek;
    private readonly bool _domRestricted;
    private readonly bool _dowRestricted;

    /// <summary>The normalized 5-field cron expression.</summary>
    public string Expression { get; }

    private CronSchedule(
        string expression,
        ulong minutes,
        uint hours,
        uint daysOfMonth,
        uint months,
        uint daysOfWeek,
        bool domRestricted,
        bool dowRestricted)
    {
        Expression = expression;
        _minutes = minutes;
        _hours = hours;
        _daysOfMonth = daysOfMonth;
        _months = months;
        _daysOfWeek = daysOfWeek;
        _domRestricted = domRestricted;
        _dowRestricted = dowRestricted;
    }

    /// <summary>Parses a 5-field UTC cron expression or throws <see cref="FormatException"/>.</summary>
    public static CronSchedule Parse(string expression)
    {
        if (!TryParse(expression, out var schedule) || schedule is null)
            throw new FormatException($"Invalid 5-field UTC cron expression: '{expression}'.");

        return schedule;
    }

    /// <summary>Attempts to parse a 5-field UTC cron expression.</summary>
    public static bool TryParse(string? expression, out CronSchedule? schedule)
    {
        schedule = null;
        if (string.IsNullOrWhiteSpace(expression))
            return false;

        var parts = expression.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 5)
            return false;

        if (!TryParseField(parts[0], 0, 59, out var minutes, out _) ||
            !TryParseField(parts[1], 0, 23, out var hours, out _) ||
            !TryParseField(parts[2], 1, 31, out var dom, out var domRestricted) ||
            !TryParseField(parts[3], 1, 12, out var months, out _) ||
            !TryParseField(parts[4], 0, 7, out var dow, out var dowRestricted))
        {
            return false;
        }

        // Normalize Sunday = 7 to 0
        if ((dow & (1UL << 7)) != 0)
        {
            dow |= 1UL;
            dow &= ~(1UL << 7);
        }

        schedule = new CronSchedule(
            string.Join(' ', parts),
            minutes,
            (uint)hours,
            (uint)dom,
            (uint)months,
            (uint)dow,
            domRestricted,
            dowRestricted);
        return true;
    }

    /// <summary>
    /// Computes the first UTC occurrence strictly after <paramref name="afterUtc"/>.
    /// </summary>
    public DateTimeOffset GetNextOccurrenceUtc(DateTimeOffset afterUtc)
    {
        var utc = afterUtc.ToUniversalTime();
        var candidate = new DateTime(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, DateTimeKind.Utc)
            .AddMinutes(1);
        var limit = candidate.AddYears(8);

        while (candidate < limit)
        {
            if (((_months >> candidate.Month) & 1U) == 0)
            {
                candidate = new DateTime(candidate.Year, candidate.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
                continue;
            }

            if (!MatchesDay(candidate))
            {
                candidate = candidate.Date.AddDays(1);
                continue;
            }

            if (((_hours >> candidate.Hour) & 1U) == 0)
            {
                candidate = new DateTime(candidate.Year, candidate.Month, candidate.Day, candidate.Hour, 0, 0, DateTimeKind.Utc)
                    .AddHours(1);
                continue;
            }

            if (((_minutes >> candidate.Minute) & 1UL) == 0)
            {
                candidate = candidate.AddMinutes(1);
                continue;
            }

            return new DateTimeOffset(candidate, TimeSpan.Zero);
        }

        throw new InvalidOperationException($"No UTC occurrence found for cron expression '{Expression}' within 8 years.");
    }

    private bool MatchesDay(DateTime candidate)
    {
        var domMatch = ((_daysOfMonth >> candidate.Day) & 1U) != 0;
        var dowMatch = ((_daysOfWeek >> (int)candidate.DayOfWeek) & 1U) != 0;

        if (_domRestricted && _dowRestricted)
            return domMatch || dowMatch;

        return domMatch && dowMatch;
    }

    private static bool TryParseField(string field, int min, int max, out ulong mask, out bool isRestricted)
    {
        mask = 0;
        isRestricted = !string.Equals(field, "*", StringComparison.Ordinal);

        var segments = field.Split(',');
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment))
                return false;

            var step = 1;
            var rangePart = segment;
            var slashIndex = segment.IndexOf('/');
            if (slashIndex >= 0)
            {
                rangePart = segment[..slashIndex];
                var stepPart = segment[(slashIndex + 1)..];
                if (!int.TryParse(stepPart, NumberStyles.None, CultureInfo.InvariantCulture, out step) || step <= 0)
                    return false;
            }

            int start;
            int end;
            if (string.Equals(rangePart, "*", StringComparison.Ordinal))
            {
                start = min;
                end = max;
            }
            else
            {
                var dashIndex = rangePart.IndexOf('-');
                if (dashIndex >= 0)
                {
                    if (!int.TryParse(rangePart[..dashIndex], NumberStyles.None, CultureInfo.InvariantCulture, out start) ||
                        !int.TryParse(rangePart[(dashIndex + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out end))
                    {
                        return false;
                    }
                }
                else
                {
                    if (!int.TryParse(rangePart, NumberStyles.None, CultureInfo.InvariantCulture, out start))
                        return false;
                    end = slashIndex >= 0 ? max : start;
                }
            }

            if (start < min || end > max || start > end)
                return false;

            for (var value = start; value <= end; value += step)
            {
                mask |= 1UL << value;
            }
        }

        return mask != 0;
    }
}
