namespace Aiflow.Core;

/// <summary>One recorded snapshot of a subscription limit window.</summary>
public sealed record LimitSample(
    string Provider,
    string? Account,
    string? Plan,
    string Window,
    DateTimeOffset ResetsAt,
    int? DurationMinutes,
    double UsedPercent,
    DateTimeOffset FetchedAt);
