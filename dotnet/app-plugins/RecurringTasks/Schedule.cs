using System.Globalization;
using System.Text.RegularExpressions;
using Cronos;

namespace RecurringTasks;

/// <summary>
/// When a record runs, in the local time of the computer. <c>hours</c>: <see cref="Start"/> plus whole multiples of
/// <see cref="Every"/> hours of elapsed time. <c>week</c>: at <see cref="Time"/> on <see cref="Days"/> (Monday is 1).
/// <c>cron</c>: five fields. The last two follow Cronos over the changes of daylight saving time: a time in the skipped hour
/// runs at the end of the gap, a fixed time in the repeated hour runs once, an interval runs in both hours.
/// </summary>
internal sealed partial record Schedule
{
    public const string Hours = "hours";
    public const string Week = "week";
    public const string ByCron = "cron";

    private const string StartFormat = "yyyy-MM-dd'T'HH:mm";
    private const int MaxCron = 200;

    public string Kind { get; init; } = string.Empty;

    public int? Every { get; init; }

    /// <summary>A local date and time, <c>2030-01-31T09:00</c>.</summary>
    public string? Start { get; init; }

    public IReadOnlyList<int>? Days { get; init; }

    /// <summary>A local time, <c>09:00</c>.</summary>
    public string? Time { get; init; }

    public string? Cron { get; init; }

    /// <summary>Only the fields of its kind, each written in one way; two schedules with the same meaning are then equal in <see cref="Same"/>.</summary>
    public Schedule Clean() => Kind switch
    {
        Hours => new Schedule { Kind = Kind, Every = Every, Start = Start?.Trim() },
        Week => new Schedule { Kind = Kind, Days = [.. (Days ?? []).Distinct().Order()], Time = Time?.Trim() },
        ByCron => new Schedule { Kind = Kind, Cron = string.Join(' ', Fields()) },
        _ => new Schedule { Kind = Kind },
    };

    public bool Same(Schedule other) =>
        (Kind, Every, Start, Time, Cron) == (other.Kind, other.Every, other.Start, other.Time, other.Cron)
        && (Days ?? []).SequenceEqual(other.Days ?? []);

    /// <summary>The field that is wrong, <c>never</c> for an expression that has no run after <paramref name="now"/>, or null.</summary>
    public string? Problem(DateTimeOffset now, TimeZoneInfo zone)
    {
        switch (Kind)
        {
            case Hours:
                return Every is not (>= 1 and <= 720) ? "every" : StartTime() is null ? "start" : null;
            case Week:
                return Days is not { Count: > 0 } || Days.Any(d => d is < 1 or > 7) ? "days" : ClockTime() is null ? "time" : null;
            case ByCron:
                return Expression() is not { } cron ? "cron" : cron.GetNextOccurrence(now, zone) is null ? "never" : null;
            default:
                return "kind";
        }
    }

    /// <summary>The first run after this moment, or null when there is none. The schedule has no <see cref="Problem"/>.</summary>
    public DateTimeOffset? Next(DateTimeOffset after, TimeZoneInfo zone)
    {
        if (Kind != Hours)
        {
            return Expression()?.GetNextOccurrence(after, zone)?.ToUniversalTime();
        }

        var start = Instant(StartTime()!.Value, zone);
        var every = TimeSpan.FromHours(Every!.Value).Ticks;
        return after < start ? start : start.AddTicks((((after - start).Ticks / every) + 1) * every);
    }

    /// <summary>A time in the skipped hour is the end of the gap, one in the repeated hour the first of the two.</summary>
    private static DateTimeOffset Instant(DateTime local, TimeZoneInfo zone)
    {
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }

        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    private DateTime? StartTime() =>
        DateTime.TryParseExact(Start, StartFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) && at.Year is >= 2000 and < 2200 ? at : null;

    private TimeOnly? ClockTime() =>
        TimeOnly.TryParseExact(Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;

    private string[] Fields() => (Cron ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private CronExpression? Expression()
    {
        if (Kind == Week)
        {
            var at = ClockTime()!.Value;
            return CronExpression.Parse(string.Create(CultureInfo.InvariantCulture, $"{at.Minute} {at.Hour} * * {string.Join(',', Days!)}"));
        }

        // Cronos also reads the words (@daily) and H, a value of its choice: neither is one of the five fields that the page explains.
        var text = string.Join(' ', Fields());
        return Fields().Length == 5 && text.Length <= MaxCron && !text.Contains('@', StringComparison.Ordinal) && !Hash().IsMatch(text)
            && CronExpression.TryParse(text, out var cron) ? cron : null;
    }

    [GeneratedRegex("(?<![A-Z])H(?![A-Z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Hash();
}
