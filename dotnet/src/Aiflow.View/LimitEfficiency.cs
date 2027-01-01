using System.Globalization;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Tools;
using Aiflow.Tools.Sessions;

namespace Aiflow.View;

/// <summary>
/// Correlates recorded subscription limit snapshots (<see cref="LimitSample"/>) with timestamped session messages and
/// reviewer runs across all projects on the machine to estimate tokens and API-equivalent cost per 1% of each limit
/// window.
/// </summary>
public static class LimitEfficiency
{
    /// <summary>Windows below this peak usage percentage are excluded from per-1% medians and live estimates.</summary>
    public const double MinPercent = 5;

    /// <summary>A drop in used_percent larger than this within one window splits a new sub-window segment.</summary>
    public const double RedeemedDropPoints = 5;

    /// <summary>Extra lookback before <c>since</c> so windows that started earlier (such as a month window) are loaded in full.</summary>
    public static readonly TimeSpan MaxWindowLookback = TimeSpan.FromDays(35);

    /// <summary>Default requested period in days.</summary>
    public const int DefaultDays = 30;

    /// <summary>Maximum requested period in days.</summary>
    public const int MaxDays = 90;

    private static readonly string[] WindowOrder = ["five_hour", "day", "week", "month"];

    /// <summary>One timestamped token/cost event mapped to a subscription provider.</summary>
    public sealed record UsageEvent(
        string Subscription,
        string Model,
        DateTimeOffset At,
        long TokensNoCache,
        long TokensAll,
        double? Cost);

    /// <summary>Empty response payload (used when <c>IPanelLimits</c> is unavailable or there are no samples).</summary>
    public static JsonObject Empty() => new()
    {
        ["min_percent"] = MinPercent,
        ["summary"] = new JsonArray(),
        ["windows"] = new JsonArray(),
    };

    /// <summary>Parses and clamps <c>?days=</c> to <c>1..90</c>, defaulting to <see cref="DefaultDays"/>.</summary>
    public static int ClampDays(string? raw) =>
        int.TryParse(string.IsNullOrWhiteSpace(raw) ? DefaultDays.ToString(CultureInfo.InvariantCulture) : raw.Trim(),
            NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, 1, MaxDays)
            : DefaultDays;

    /// <summary>The earliest sample timestamp to load so windows overlapping <paramref name="since"/> are complete.</summary>
    public static DateTimeOffset SampleLookbackSince(DateTimeOffset since) => since - MaxWindowLookback;

    /// <summary>
    /// Computes machine-wide per-window and median per-1% subscription efficiency from <paramref name="samples"/> and
    /// all projects in <paramref name="stores"/>.
    /// </summary>
    public static JsonObject Build(
        IEnumerable<Store> stores,
        IReadOnlyList<LimitSample> samples,
        int days = DefaultDays,
        TimeProvider? clock = null,
        bool? goKey = null,
        IReadOnlyDictionary<string, Price>? prices = null,
        Func<string?, string?, string?>? resolveSubscription = null)
    {
        clock ??= TimeProvider.System;
        var now = Time.Now(clock);
        var since = now.AddDays(-Math.Clamp(days, 1, MaxDays));
        var buckets = GroupBuckets(samples, since);
        if (buckets.Count == 0)
        {
            return Empty();
        }

        var earliestStart = buckets.Min(b => b.StartedAt);
        var key = goKey ?? GlobalSettings.KeySet();
        var resolver = resolveSubscription ?? ((tool, model) => Subscriptions.Of(tool, model, key));
        var priceTable = prices ?? Prices.Table();
        var events = CollectEvents(stores, earliestStart, clock, resolver, priceTable);
        return AggregateBuckets(buckets, events, now);
    }

    /// <summary>
    /// Pure aggregation from pre-collected <paramref name="samples"/> and <paramref name="events"/> for windows with
    /// <c>resets_at &gt;= since</c>.
    /// </summary>
    public static JsonObject Aggregate(
        IReadOnlyList<LimitSample> samples,
        IReadOnlyList<UsageEvent> events,
        DateTimeOffset since,
        DateTimeOffset now)
    {
        var buckets = GroupBuckets(samples, since);
        return buckets.Count == 0 ? Empty() : AggregateBuckets(buckets, events, now);
    }

    /// <summary>
    /// Collects deduplicated session, coordinator and reviewer usage events at or after <paramref name="since"/> across
    /// all <paramref name="stores"/>.
    /// </summary>
    public static List<UsageEvent> CollectEvents(
        IEnumerable<Store> stores,
        DateTimeOffset since,
        TimeProvider clock,
        Func<string?, string?, string?> resolveSubscription,
        IReadOnlyDictionary<string, Price> prices)
    {
        var logsSince = since - TimeSpan.FromDays(1);
        var events = new List<UsageEvent>();
        foreach (var store in stores)
        {
            try
            {
                CollectProjectEvents(store, since, logsSince, clock, resolveSubscription, prices, events);
            }
#pragma warning disable CA1031 // one broken project does not take machine-wide limit stats down
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }

        return events;
    }

    private static void CollectProjectEvents(
        Store store,
        DateTimeOffset since,
        DateTimeOffset logsSince,
        TimeProvider clock,
        Func<string?, string?, string?> resolveSubscription,
        IReadOnlyDictionary<string, Price> prices,
        List<UsageEvent> dest)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void CollectSession(string? sessionId, string tool)
        {
            foreach (var (mid, message) in Transcripts.SessionMessages(sessionId, logsSince, clock))
            {
                if (Time.ParseIso(message.At) is not { } at || at < since || !seen.Add(mid))
                {
                    continue;
                }

                var tokensNoCache = message.Input + message.Output + message.CacheWrite;
                var tokensAll = tokensNoCache + message.CacheRead;
                if (tokensAll <= 0)
                {
                    continue;
                }

                var sub = resolveSubscription(tool, message.Model);
                if (sub is null)
                {
                    continue;
                }

                var cost = Prices.UsageCost(message.Model, message.Usage(), prices);
                dest.Add(new UsageEvent(sub, message.Model, at, tokensNoCache, tokensAll, cost));
            }
        }

        foreach (var task in store.Tasks())
        {
            var id = JsonRead.Str(task["id"]);
            foreach (var (_, list) in JsonRead.Or(task["sessions"], null) as JsonObject ?? [])
            {
                foreach (var entry in (list as JsonArray ?? []).OfType<JsonObject>())
                {
                    var sessionId = JsonRead.AsString(entry["session_id"]);
                    var tool = ResolveTaskSessionTool(entry, sessionId);
                    CollectSession(sessionId, tool);
                }
            }

            foreach (var run in Usage.ReviewerRuns(store, id))
            {
                if (Time.ParseIso(JsonRead.AsString(run["at"])) is not { } at || at < since)
                {
                    continue;
                }

                var input = Formats.Count(run["input"]);
                var output = Formats.Count(run["output"]);
                var cacheRead = Formats.Count(run["cache_read"]);
                var cacheWrite = Formats.Count(run["cache_write"]);
                var tokensNoCache = input + output + cacheWrite;
                var tokensAll = tokensNoCache + cacheRead;
                if (tokensAll <= 0)
                {
                    continue;
                }

                var tool = ResolveReviewerTool(run);
                var model = JsonRead.Truthy(run["model"]) ? JsonRead.Str(run["model"]) : tool;
                var sub = resolveSubscription(tool, model);
                if (sub is null)
                {
                    continue;
                }

                var cost = Prices.RunCost(run, model, prices);
                dest.Add(new UsageEvent(sub, model, at, tokensNoCache, tokensAll, cost));
            }
        }

        foreach (var (sid, _) in Usage.CoordinatorSessions(store))
        {
            var tool = HostedSessions.ToolOf(sid) ?? "claude";
            CollectSession(sid, tool);
        }
    }

    private static string ResolveTaskSessionTool(JsonObject entry, string? sessionId)
    {
        if (JsonRead.AsString(entry["tool"]) is { Length: > 0 } explicitTool)
        {
            return explicitTool;
        }

        if (HostedSessions.ToolOf(JsonRead.AsString(entry["id"])) is { Length: > 0 } fromId)
        {
            return fromId;
        }

        return HostedSessions.ToolOf(sessionId) ?? "claude";
    }

    private static string ResolveReviewerTool(JsonObject run) =>
        HostedSessions.ToolOf(JsonRead.AsString(run["hosted_sid"]))
        ?? (JsonRead.AsString(run["tool"]) is { Length: > 0 } tool ? tool : "opencode");

    private static List<WindowBucket> GroupBuckets(IReadOnlyList<LimitSample> samples, DateTimeOffset since)
    {
        if (samples.Count == 0)
        {
            return [];
        }

        var ordered = samples.OrderBy(s => s.FetchedAt).ThenBy(s => s.ResetsAt).ToList();
        var buckets = new List<WindowBucket>();
        foreach (var sample in ordered)
        {
            var bucket = buckets.LastOrDefault(b =>
                !b.IsClosed
                && string.Equals(b.Provider, sample.Provider, StringComparison.Ordinal)
                && string.Equals(b.Account, sample.Account, StringComparison.Ordinal)
                && string.Equals(b.Window, sample.Window, StringComparison.Ordinal)
                && (sample.ResetsAt - b.ResetsAt).Duration() <= LimitWindowLength.SameWindow);

            if (bucket is not null && bucket.LastUsedPercent - sample.UsedPercent > RedeemedDropPoints)
            {
                bucket.IsClosed = true;
                buckets.Add(new WindowBucket(sample, segmentStartedAt: sample.FetchedAt));
                continue;
            }

            if (bucket is null)
            {
                buckets.Add(new WindowBucket(sample, segmentStartedAt: null));
            }
            else
            {
                bucket.Add(sample);
            }
        }

        return [.. buckets.Where(b => b.ResetsAt >= since)];
    }

    private static JsonObject AggregateBuckets(
        List<WindowBucket> buckets,
        IReadOnlyList<UsageEvent> events,
        DateTimeOffset now)
    {
        var eventsBySub = events
            .GroupBy(e => e.Subscription, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => e.At).ToList(), StringComparer.Ordinal);

        var evaluated = new List<WindowMetrics>(buckets.Count);
        foreach (var bucket in buckets)
        {
            var current = !bucket.IsClosed && bucket.ResetsAt > now;
            var startedAt = bucket.StartedAt;
            var endAt = bucket.EndAt;
            var usedPercent = bucket.Samples.Max(s => s.UsedPercent);
            var subEvents = eventsBySub.TryGetValue(bucket.Provider, out var list)
                ? list.Where(e => e.At >= startedAt && e.At <= endAt).ToList()
                : [];

            long tokensNoCache = 0;
            long tokensAll = 0;
            double costSum = 0;
            var hasUnpriced = false;
            var byModel = new Dictionary<string, (long NoCache, long All)>(StringComparer.Ordinal);
            foreach (var ev in subEvents)
            {
                tokensNoCache += ev.TokensNoCache;
                tokensAll += ev.TokensAll;
                if (ev.Cost is { } c)
                {
                    costSum += c;
                }
                else if (ev.TokensNoCache > 0 || ev.TokensAll > 0)
                {
                    hasUnpriced = true;
                }

                byModel.TryGetValue(ev.Model, out var existing);
                byModel[ev.Model] = (existing.NoCache + ev.TokensNoCache, existing.All + ev.TokensAll);
            }

            var cost = hasUnpriced ? (double?)null : costSum;
            var unexplained = ComputeUnexplained(bucket.Samples, subEvents);
            var qualifying = usedPercent >= MinPercent;
            var costPerPercent = qualifying && cost is { } priced ? ExactNumbers.Round(priced / usedPercent, 4) : (double?)null;
            var tokensNoCachePerPercent = qualifying ? ExactNumbers.Round(tokensNoCache / usedPercent, 2) : (double?)null;
            var tokensAllPerPercent = qualifying ? ExactNumbers.Round(tokensAll / usedPercent, 2) : (double?)null;

            evaluated.Add(new WindowMetrics(
                bucket.Provider,
                Subscriptions.Name(bucket.Provider),
                bucket.Plan,
                bucket.Window,
                startedAt,
                bucket.ResetsAt,
                current,
                usedPercent,
                tokensNoCache,
                tokensAll,
                cost,
                costPerPercent,
                tokensNoCachePerPercent,
                tokensAllPerPercent,
                unexplained,
                byModel,
                qualifying));
        }

        var providerOrder = Subscriptions.AllProviders()
            .Select((s, index) => (s.Id, index))
            .ToDictionary(x => x.Id, x => x.index, StringComparer.Ordinal);

        var summaryRows = new JsonArray();
        var grouped = evaluated
            .GroupBy(w => (w.Provider, w.Window))
            .OrderBy(g => providerOrder.TryGetValue(g.Key.Provider, out var idx) ? idx : int.MaxValue)
            .ThenBy(g => g.Key.Provider, StringComparer.Ordinal)
            .ThenBy(g => WindowRank(g.Key.Window))
            .ThenBy(g => g.Key.Window, StringComparer.Ordinal);

        foreach (var group in grouped)
        {
            var qualifying = group.Where(w => w.Qualifying).ToList();
            var current = group
                .Where(w => w.Current)
                .OrderByDescending(w => w.ResetsAt)
                .ThenByDescending(w => w.StartedAt)
                .FirstOrDefault();
            if (qualifying.Count == 0 && current is null)
            {
                continue;
            }

            var plan = current?.Plan
                ?? group.OrderByDescending(w => w.ResetsAt).Select(w => w.Plan).FirstOrDefault(p => p is { Length: > 0 });

            var costs = qualifying.Where(w => w.CostPerPercent.HasValue).Select(w => w.CostPerPercent!.Value).ToList();
            var noCache = qualifying.Select(w => w.TokensNoCachePerPercent!.Value).ToList();
            var all = qualifying.Select(w => w.TokensAllPerPercent!.Value).ToList();

            var combinedModels = new Dictionary<string, (long NoCache, long All)>(StringComparer.Ordinal);
            foreach (var w in qualifying)
            {
                foreach (var (model, counts) in w.ByModel)
                {
                    combinedModels.TryGetValue(model, out var prev);
                    combinedModels[model] = (prev.NoCache + counts.NoCache, prev.All + counts.All);
                }
            }

            summaryRows.Add(new JsonObject
            {
                ["provider"] = group.Key.Provider,
                ["provider_name"] = Subscriptions.Name(group.Key.Provider),
                ["plan"] = plan,
                ["window"] = group.Key.Window,
                ["windows_count"] = qualifying.Count,
                ["median_cost_per_percent"] = costs.Count > 0 ? ExactNumbers.Round(Median(costs), 4) : null,
                ["median_tokens_no_cache_per_percent"] = noCache.Count > 0 ? ExactNumbers.Round(Median(noCache), 2) : null,
                ["median_tokens_all_per_percent"] = all.Count > 0 ? ExactNumbers.Round(Median(all), 2) : null,
                ["current_used_percent"] = current is not null ? ExactNumbers.Round(current.UsedPercent, 1) : null,
                ["current_cost_per_percent"] = current is { Qualifying: true } ? current.CostPerPercent : null,
                ["current_tokens_no_cache_per_percent"] = current is { Qualifying: true } ? current.TokensNoCachePerPercent : null,
                ["models"] = ModelSharesJson(combinedModels),
            });
        }

        var windowRows = new JsonArray();
        foreach (var w in evaluated
            .Where(w => w.Qualifying)
            .OrderByDescending(w => w.ResetsAt)
            .ThenByDescending(w => w.StartedAt)
            .ThenBy(w => w.Provider, StringComparer.Ordinal)
            .ThenBy(w => w.Window, StringComparer.Ordinal))
        {
            windowRows.Add(new JsonObject
            {
                ["provider"] = w.Provider,
                ["provider_name"] = w.ProviderName,
                ["plan"] = w.Plan,
                ["window"] = w.Window,
                ["started_at"] = Time.Iso(w.StartedAt.ToUniversalTime()),
                ["resets_at"] = Time.Iso(w.ResetsAt.ToUniversalTime()),
                ["current"] = w.Current,
                ["used_percent"] = ExactNumbers.Round(w.UsedPercent, 1),
                ["tokens_no_cache"] = w.TokensNoCache,
                ["tokens_all"] = w.TokensAll,
                ["cost"] = w.Cost is { } c ? ExactNumbers.Round(c, 4) : null,
                ["cost_per_percent"] = w.CostPerPercent,
                ["tokens_no_cache_per_percent"] = w.TokensNoCachePerPercent,
                ["tokens_all_per_percent"] = w.TokensAllPerPercent,
                ["unexplained_percent"] = ExactNumbers.Round(w.UnexplainedPercent, 1),
                ["models"] = ModelSharesJson(w.ByModel),
            });
        }

        return new JsonObject
        {
            ["min_percent"] = MinPercent,
            ["summary"] = summaryRows,
            ["windows"] = windowRows,
        };
    }

    private static double ComputeUnexplained(List<LimitSample> samples, List<UsageEvent> events)
    {
        double unexplained = 0;
        for (var i = 1; i < samples.Count; i++)
        {
            var prev = samples[i - 1];
            var curr = samples[i];
            var delta = curr.UsedPercent - prev.UsedPercent;
            if (delta <= 0)
            {
                continue;
            }

            var hasActivity = events.Any(e =>
                e.At > prev.FetchedAt
                && e.At <= curr.FetchedAt
                && (e.TokensNoCache > 0 || e.TokensAll > 0));
            if (!hasActivity)
            {
                unexplained += delta;
            }
        }

        return unexplained;
    }

    private static JsonArray ModelSharesJson(Dictionary<string, (long NoCache, long All)> byModel)
    {
        var totalNoCache = byModel.Values.Sum(v => v.NoCache);
        var totalAll = byModel.Values.Sum(v => v.All);
        if (totalNoCache <= 0 && totalAll <= 0)
        {
            return new JsonArray();
        }

        var useNoCache = totalNoCache > 0;
        var denominator = (double)(useNoCache ? totalNoCache : totalAll);
        var shares = byModel
            .Select(kv => (Model: kv.Key, Share: (useNoCache ? kv.Value.NoCache : kv.Value.All) / denominator))
            .Where(x => x.Share > 0)
            .OrderByDescending(x => x.Share)
            .ThenBy(x => x.Model, StringComparer.Ordinal);

        var result = new JsonArray();
        foreach (var (model, share) in shares)
        {
            result.Add(new JsonObject
            {
                ["model"] = model,
                ["share"] = ExactNumbers.Round(share, 4),
            });
        }

        return result;
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2.0;
    }

    private static int WindowRank(string window)
    {
        var idx = Array.IndexOf(WindowOrder, window);
        return idx >= 0 ? idx : int.MaxValue;
    }

    private sealed class WindowBucket
    {
        private readonly DateTimeOffset? _segmentStartedAt;

        public WindowBucket(LimitSample first, DateTimeOffset? segmentStartedAt)
        {
            Provider = first.Provider;
            Account = first.Account;
            Plan = first.Plan;
            Window = first.Window;
            ResetsAt = first.ResetsAt;
            DurationMinutes = first.DurationMinutes;
            LastUsedPercent = first.UsedPercent;
            _segmentStartedAt = segmentStartedAt;
            Samples.Add(first);
        }

        public string Provider { get; }

        public string? Account { get; }

        public string? Plan { get; private set; }

        public string Window { get; }

        public DateTimeOffset ResetsAt { get; private set; }

        public int? DurationMinutes { get; private set; }

        public double LastUsedPercent { get; private set; }

        public bool IsClosed { get; set; }

        public List<LimitSample> Samples { get; } = [];

        public DateTimeOffset StartedAt =>
            _segmentStartedAt ?? LimitWindowLength.StartedAt(Window, ResetsAt, DurationMinutes);

        public DateTimeOffset EndAt => Samples[^1].FetchedAt;

        public void Add(LimitSample sample)
        {
            Samples.Add(sample);
            ResetsAt = sample.ResetsAt;
            if (sample.Plan is { Length: > 0 })
            {
                Plan = sample.Plan;
            }

            if (sample.DurationMinutes is > 0)
            {
                DurationMinutes = sample.DurationMinutes;
            }

            LastUsedPercent = sample.UsedPercent;
        }
    }

    private sealed record WindowMetrics(
        string Provider,
        string ProviderName,
        string? Plan,
        string Window,
        DateTimeOffset StartedAt,
        DateTimeOffset ResetsAt,
        bool Current,
        double UsedPercent,
        long TokensNoCache,
        long TokensAll,
        double? Cost,
        double? CostPerPercent,
        double? TokensNoCachePerPercent,
        double? TokensAllPerPercent,
        double UnexplainedPercent,
        Dictionary<string, (long NoCache, long All)> ByModel,
        bool Qualifying);
}
