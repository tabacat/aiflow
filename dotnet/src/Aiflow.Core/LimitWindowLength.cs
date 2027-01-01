namespace Aiflow.Core;

/// <summary>Shared duration and start-time calculations for subscription limit windows.</summary>
public static class LimitWindowLength
{
    /// <summary>Two reset times within this span belong to the same window (tolerates API poll jitter).</summary>
    public static readonly TimeSpan SameWindow = TimeSpan.FromSeconds(60);

    /// <summary>The length of a window: explicit <paramref name="durationMinutes"/>, 5 h, 24 h, 7 days, or the billing month that ends at <paramref name="resetsAt"/>.</summary>
    public static TimeSpan Length(string id, DateTimeOffset? resetsAt, int? durationMinutes = null) =>
        durationMinutes is > 0 ? TimeSpan.FromMinutes(durationMinutes.Value) : id switch
        {
            "five_hour" => TimeSpan.FromHours(5),
            "day" => TimeSpan.FromDays(1),
            "week" => TimeSpan.FromDays(7),
            _ => resetsAt is { } r ? r - r.AddMonths(-1) : TimeSpan.FromDays(30),
        };

    /// <summary>The start time of a window ending at <paramref name="resetsAt"/>.</summary>
    public static DateTimeOffset StartedAt(string id, DateTimeOffset resetsAt, int? durationMinutes = null) =>
        resetsAt - Length(id, resetsAt, durationMinutes);
}
