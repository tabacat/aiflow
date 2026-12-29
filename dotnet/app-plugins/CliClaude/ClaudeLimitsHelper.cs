using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;

namespace CliClaude;

internal sealed class ClaudeLimitsHelper(
    Func<HttpMessageHandler>? httpFactory = null,
    TimeProvider? clock = null,
    Func<string>? claudeConfigDir = null,
    Func<string>? claudeAccountFile = null)
{
    public static readonly TimeSpan SameWindow = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan FetchEvery = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(30);
    private const double DipPoints = 5.0;
    private const string UsageUrl = "https://api.anthropic.com/api/oauth/usage";

    private readonly Lock _gate = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, (DateTimeOffset Reset, double Used)> _shown = new(StringComparer.Ordinal);
    private List<CliLimitWindow>? _pollWindows;
    private DateTimeOffset? _pollAt;
    private string? _pollReason;
    private DateTimeOffset? _pollRetryAt;
    private TimeSpan? _backoff;
    private bool _noLogin;
    private DateTime? _noLoginMtime;

    public static bool WasReset(double before, double now) => before - now > DipPoints;

    public async Task<CliLimitsResult> ReadAsync(CliLimitsRequest request, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var configDir = claudeConfigDir?.Invoke() ?? ResolveClaudeConfigDir();
        var accountFile = claudeAccountFile?.Invoke() ?? (claudeConfigDir is not null ? Path.Combine(configDir, ".claude.json") : ResolveClaudeAccountFile());
        var (accountUuid, orgUuid) = ReadAccountUuids(accountFile);

        var (snapWindows, snapAt) = ReadSessionSnapshot(request.Home);

        if (request.PollApi)
        {
            await PollIfDueAsync(configDir, now, ct).ConfigureAwait(false);
        }

        List<CliLimitWindow>? pollWindows;
        DateTimeOffset? pollAt;
        string? pollReason;
        lock (_gate)
        {
            pollWindows = _pollWindows;
            pollAt = _pollAt;
            pollReason = _pollReason;
        }

        var fromPoll = false;
        var merged = new List<CliLimitWindow>();
        foreach (var key in new[] { "five_hour", "week" })
        {
            var s = snapWindows.FirstOrDefault(w => w.Key == key);
            var p = request.PollApi ? pollWindows?.FirstOrDefault(w => w.Key == key) : null;
            if (Choose(s, snapAt, p, pollAt) is not { } chosen)
            {
                continue;
            }

            if (ReferenceEquals(chosen.Source, p))
            {
                fromPoll = true;
            }

            merged.Add(chosen.Window);
        }

        List<CliLimitWindow> guarded;
        lock (_gate)
        {
            guarded = Guard(merged);
        }

        string state;
        string source;
        DateTimeOffset? fetchedAt;
        if (fromPoll)
        {
            state = pollReason is null ? "ok" : pollReason;
            source = "claude_api";
            fetchedAt = pollAt;
        }
        else if (guarded.Count > 0)
        {
            state = "ok";
            source = "claude_sessions";
            fetchedAt = snapAt;
        }
        else if (request.PollApi && pollReason is not null)
        {
            state = pollReason;
            source = "claude_api";
            fetchedAt = null;
        }
        else
        {
            state = "no_snapshot";
            source = "claude_sessions";
            fetchedAt = null;
        }

        return new CliLimitsResult
        {
            Provider = "claude",
            State = state,
            AccountId = accountUuid,
            UserId = orgUuid,
            Windows = guarded,
            Complete = false,
            Source = source,
            FetchedAt = fetchedAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        };
    }

    private async Task PollIfDueAsync(string configDir, DateTimeOffset now, CancellationToken ct)
    {
        var credPath = Path.Combine(configDir, ".credentials.json");
        DateTime? mtime = null;
        try
        {
            if (File.Exists(credPath))
            {
                mtime = File.GetLastWriteTimeUtc(credPath);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        lock (_gate)
        {
            if ((_noLogin && _noLoginMtime == mtime)
                || (_pollRetryAt is { } retry && now < retry))
            {
                return;
            }
        }

        var login = ReadCredentials(credPath);
        if (login is null || (login.Value.ExpiresAt is { } exp && exp <= now))
        {
            lock (_gate)
            {
                _noLogin = true;
                _noLoginMtime = mtime;
                _pollReason = "no_login";
            }

            return;
        }

        var (outcome, windows, reason, retryAfter) = await FetchUsageAsync(login.Value.Token, ct).ConfigureAwait(false);
        lock (_gate)
        {
            _noLogin = outcome == Outcome.NoLogin;
            _noLoginMtime = _noLogin ? mtime : null;
            _pollReason = reason;
            if (outcome == Outcome.Ok)
            {
                _pollWindows = windows;
                _pollAt = now;
                _backoff = null;
                _pollRetryAt = null;
            }
            else if (outcome == Outcome.RateLimited)
            {
                _backoff = retryAfter ?? TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, (_backoff ?? FetchEvery).Ticks * 2));
                _pollRetryAt = now + _backoff;
            }
        }
    }

    private enum Outcome { Ok, NoLogin, RateLimited, Failed }

    private async Task<(Outcome Outcome, List<CliLimitWindow> Windows, string? Reason, TimeSpan? RetryAfter)> FetchUsageAsync(
        string token, CancellationToken ct)
    {
        try
        {
            using var handler = httpFactory?.Invoke() ?? new HttpClientHandler();
            using var client = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(10) };
            using var req = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Add("anthropic-beta", "oauth-2025-04-20");
            req.Headers.Add("anthropic-version", "2023-06-01");
            req.Headers.TryAddWithoutValidation("User-Agent", "claude-cli/2.1.0 (external, cli)");

            using var res = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return (Outcome.NoLogin, [], "no_login", null);
            }

            if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                TimeSpan? retryAfter = null;
                if (res.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
                {
                    retryAfter = delta;
                }
                else if (res.Headers.RetryAfter?.Date is { } date)
                {
                    var wait = date - _clock.GetUtcNow();
                    if (wait > TimeSpan.Zero)
                    {
                        retryAfter = wait;
                    }
                }

                return (Outcome.RateLimited, [], "rate_limited", retryAfter);
            }

            if (!res.IsSuccessStatusCode)
            {
                return (Outcome.Failed, [], "bad_response", null);
            }

            var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (JsonNode.Parse(text) is not JsonObject root)
            {
                return (Outcome.Failed, [], "bad_response", null);
            }

            var windows = new List<CliLimitWindow>();
            TryAddApiWindow(root["five_hour"] as JsonObject, "five_hour", windows);
            TryAddApiWindow(root["seven_day"] as JsonObject, "week", windows);
            return (Outcome.Ok, windows, null, null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            return (Outcome.Failed, [], "network", null);
        }
        catch (JsonException)
        {
            return (Outcome.Failed, [], "bad_response", null);
        }
    }

    private static void TryAddApiWindow(JsonObject? obj, string key, List<CliLimitWindow> windows)
    {
        if (obj is null || !TryReadDouble(obj["utilization"], out var pct))
        {
            return;
        }

        var resetsAt = obj["resets_at"]?.GetValueKind() == JsonValueKind.String
            ? obj["resets_at"]!.GetValue<string>()
            : null;
        windows.Add(new CliLimitWindow
        {
            Key = key,
            UsedPercent = Math.Clamp(pct, 0, 100),
            ResetsAt = resetsAt,
            NotStarted = resetsAt is null && pct <= 0,
        });
    }

    private static (List<CliLimitWindow> Windows, DateTimeOffset? At) ReadSessionSnapshot(string? home)
    {
        if (string.IsNullOrWhiteSpace(home))
        {
            return ([], null);
        }

        var windows = new Dictionary<string, (CliLimitWindow Window, DateTimeOffset At)>(StringComparer.Ordinal);
        DateTimeOffset? latest = null;

        // Read persisted limits/claude.json snapshot if present
        var snapFile = Path.Combine(home, "limits", "claude.json");
        if (File.Exists(snapFile))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(snapFile)) is JsonObject doc
                    && doc["rate_limits"] is JsonObject rl)
                {
                    var captured = ParseIso(doc["captured_at"]?.GetValue<string>()) ?? DateTimeOffset.MinValue;
                    MergeRateLimits(windows, rl, captured, ref latest);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        // Also scan hosted session records for fresh adapter_state.rate_limits
        var hostedDir = Path.Combine(home, "sessions", "hosted");
        if (Directory.Exists(hostedDir))
        {
            try
            {
                foreach (var file in Directory.GetFiles(hostedDir, "*.json"))
                {
                    try
                    {
                        if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject rec)
                        {
                            continue;
                        }

                        if (rec["tool"]?.GetValue<string>() != "claude")
                        {
                            continue;
                        }

                        if (rec["adapter_state"] is JsonObject st && st["rate_limits"] is JsonObject rl)
                        {
                            var at = ParseIso(st["rate_limits_at"]?.GetValue<string>())
                                ?? ParseIso(rec["turn_at"]?.GetValue<string>())
                                ?? DateTimeOffset.MinValue;
                            MergeRateLimits(windows, rl, at, ref latest);
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                    {
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        return ([.. windows.Values.Select(v => v.Window)], latest);
    }

    private static void MergeRateLimits(
        Dictionary<string, (CliLimitWindow Window, DateTimeOffset At)> target,
        JsonObject rateLimits,
        DateTimeOffset at,
        ref DateTimeOffset? latest)
    {
        foreach (var (rawKey, key) in new[] { ("five_hour", "five_hour"), ("seven_day", "week") })
        {
            if (rateLimits[rawKey] is not JsonObject entry || !TryReadDouble(entry["used_percentage"], out var pct))
            {
                continue;
            }

            string? resetsIso = null;
            if (TryReadDouble(entry["resets_at"], out var unixSec) && unixSec > 0 && unixSec <= 253402300799)
            {
                resetsIso = DateTimeOffset.FromUnixTimeSeconds((long)unixSec).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            }
            else if (entry["resets_at"]?.GetValueKind() == JsonValueKind.String)
            {
                resetsIso = entry["resets_at"]!.GetValue<string>();
            }

            var candidate = new CliLimitWindow
            {
                Key = key,
                UsedPercent = Math.Clamp(pct, 0, 100),
                ResetsAt = resetsIso,
                NotStarted = resetsIso is null && pct <= 0,
            };

            if (target.TryGetValue(key, out var existing))
            {
                if (Choose(existing.Window, existing.At, candidate, at) is { } chosen)
                {
                    var chosenAt = ReferenceEquals(chosen.Source, candidate) ? at : existing.At;
                    target[key] = (chosen.Window, chosenAt);
                }
            }
            else
            {
                target[key] = (candidate, at);
            }

            if (at > DateTimeOffset.MinValue && (latest is null || at > latest))
            {
                latest = at;
            }
        }
    }

    public static (CliLimitWindow Window, CliLimitWindow Source)? Choose(
        CliLimitWindow? s, DateTimeOffset? snapAt,
        CliLimitWindow? p, DateTimeOffset? pollAt)
    {
        if (s is null || p is null)
        {
            return (s ?? p) is { } only ? (only, only) : null;
        }

        var pollNewer = (pollAt ?? DateTimeOffset.MinValue) >= (snapAt ?? DateTimeOffset.MinValue);
        var sr = ParseIso(s.ResetsAt);
        var pr = ParseIso(p.ResetsAt);
        if (sr is null || pr is null)
        {
            var newer = pollNewer ? p : s;
            return (newer, newer);
        }

        if (pr.Value - sr.Value > SameWindow)
        {
            return (p, p);
        }

        if (sr.Value - pr.Value > SameWindow)
        {
            return (s, s);
        }

        var (newest, older) = pollNewer ? (p, s) : (s, p);
        if (WasReset(older.UsedPercent, newest.UsedPercent))
        {
            return (newest, newest);
        }

        var used = p.UsedPercent > s.UsedPercent ? p : s.UsedPercent > p.UsedPercent ? s : newest;
        return (newest with { UsedPercent = used.UsedPercent }, used);
    }

    private List<CliLimitWindow> Guard(List<CliLimitWindow> windows)
    {
        var result = new List<CliLimitWindow>(windows.Count);
        foreach (var w in windows)
        {
            var shown = w;
            if (ParseIso(w.ResetsAt) is { } reset)
            {
                if (_shown.TryGetValue(w.Key, out var seen)
                    && (seen.Reset - reset).Duration() <= SameWindow
                    && seen.Used > w.UsedPercent
                    && !WasReset(seen.Used, w.UsedPercent))
                {
                    shown = w with { UsedPercent = seen.Used };
                }

                _shown[w.Key] = (reset, shown.UsedPercent);
            }

            result.Add(shown);
        }

        return result;
    }

    public static (string? AccountUuid, string? OrganizationUuid) ReadAccountUuids(string accountFile)
    {
        if (!File.Exists(accountFile))
        {
            return (null, null);
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(accountFile)) is not JsonObject root || root["oauthAccount"] is not JsonObject oauth)
            {
                return (null, null);
            }

            var account = oauth["accountUuid"]?.GetValue<string>()?.Trim();
            var org = oauth["organizationUuid"]?.GetValue<string>()?.Trim();
            return !string.IsNullOrWhiteSpace(account) && !string.IsNullOrWhiteSpace(org)
                ? (account, org)
                : (null, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, null);
        }
    }

    private static (string Token, DateTimeOffset? ExpiresAt)? ReadCredentials(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root || root["claudeAiOauth"] is not JsonObject oauth)
            {
                return null;
            }

            var token = oauth["accessToken"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(token))
            {
                return null;
            }

            DateTimeOffset? expiresAt = null;
            if (TryReadDouble(oauth["expiresAt"], out var ms) && ms > 0 && ms < 253402300799000d)
            {
                expiresAt = DateTimeOffset.FromUnixTimeMilliseconds((long)ms);
            }

            return (token, expiresAt);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string ResolveClaudeConfigDir()
    {
        var env = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        return !string.IsNullOrWhiteSpace(env)
            ? env.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
    }

    internal static string ResolveClaudeAccountFile()
    {
        var env = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        return !string.IsNullOrWhiteSpace(env)
            ? Path.Combine(env.Trim(), ".claude.json")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json");
    }

    private static DateTimeOffset? ParseIso(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
            ? dt
            : null;

    private static bool TryReadDouble(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue jv || jv.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        if (jv.TryGetValue(out double d) && double.IsFinite(d))
        {
            value = d;
            return true;
        }

        return false;
    }
}
