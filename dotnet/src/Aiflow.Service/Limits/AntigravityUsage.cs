using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;

namespace Aiflow.Service.Limits;

/// <summary>
/// The usage windows of the Antigravity CLI subscription. <c>agy usage --json</c> returns two independent quota groups
/// (<c>Gemini Models</c> and, when the plan includes it, <c>Claude and GPT models</c>) with 5-hour and weekly buckets.
/// Account identity comes from <c>agy login --status</c> and is immediately hashed per provider via
/// <see cref="SubscriptionAccount"/>; raw login output is never stored, logged, or sent.
/// </summary>
public static class AntigravityUsage
{
    /// <summary>The source of both Antigravity providers.</summary>
    public const string Source = "antigravity_cli";

    /// <summary>The limit of one <c>agy usage --json</c> read.</summary>
    public const int TimeoutSeconds = 20;

    /// <summary>The limit of one best-effort <c>agy login --status</c> read.</summary>
    public const int LoginTimeoutSeconds = 10;

    /// <summary>The <c>State</c> of an answer with quota windows; the other states are a reason (<see cref="LimitReasons"/>).</summary>
    public const string Ok = "ok";

    private const string SignedInPrefix = "Signed in as ";

    /// <summary>
    /// What Antigravity told at <paramref name="At"/>. <paramref name="ThirdParty"/> is null when the response has no
    /// third-party (<c>Claude and GPT models</c>) quota group.
    /// </summary>
    public sealed record Answer(string State, IReadOnlyList<LimitWindowData> Gemini, IReadOnlyList<LimitWindowData>? ThirdParty,
        DateTimeOffset At, string? Account = null, string? ThirdPartyAccount = null);

    /// <summary>The program of Antigravity CLI when it is enabled in the tools and found, else null.</summary>
    public static string? Exe(ServiceSeams seams, string home)
    {
        var spec = CliCatalog.Find(CliCatalog.Antigravity)!;
        return CliToolConfig.IsEnabled(GlobalSettings.ReadTools(home), spec, found: true) ? CliCatalog.Locate(spec, seams.Which) : null;
    }

    /// <summary>
    /// One read in the aiflow home: <c>agy usage --json</c>, and on success a best-effort <c>agy login --status</c> for
    /// the hashed account fingerprint. → the answer, or why nothing is known: the reason for a user and the cause for the log.
    /// </summary>
    public static (Answer? Answer, string Reason, string Cause) Read(ServiceSeams seams, string home, string exe)
    {
        var result = seams.Run([exe, "usage", "--json"], home, TimeoutSeconds, null);
        var at = seams.Clock.GetUtcNow();
        if (result.ExitCode != 0)
        {
            var combined = result.Stderr + "\n" + result.Stdout;
            if (ClassifyExit(combined) is { } reason)
            {
                return (new Answer(reason, [], null, at), string.Empty, string.Empty);
            }

            var cause = result.Stderr.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0)
                ?? result.Stdout.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0)
                ?? $"exit code {result.ExitCode}";
            return (null, LimitReasons.Network, cause.Length > 300 ? cause[..300] : cause);
        }

        if (Parse(result.Stdout, at) is not { } answer)
        {
            return (null, LimitReasons.BadResponse, "agy usage --json: an answer that cannot be read");
        }

        if (answer.State == Ok)
        {
            var identity = ReadIdentity(seams, home, exe);
            answer = answer with
            {
                Account = SubscriptionAccount.Of(Subscriptions.Antigravity, identity),
                ThirdPartyAccount = answer.ThirdParty is not null ? SubscriptionAccount.Of(Subscriptions.Antigravity3p, identity) : null,
            };
        }

        return (answer, string.Empty, string.Empty);
    }

    /// <summary>
    /// Classifies a non-zero exit of <c>agy usage --json</c> by its combined output; null means a transient failure
    /// (<see cref="LimitReasons.Network"/>).
    /// </summary>
    public static string? ClassifyExit(string text)
    {
        if (ContainsAny(text, "usage is not available", "no quota", "api key", "application default credentials"))
        {
            return LimitReasons.NoLimits;
        }

        if (ContainsAny(text, "not signed in", "sign in", "login", "credentials", "unauthenticated"))
        {
            return LimitReasons.NoLogin;
        }

        if (ContainsAny(text, "unknown command", "unknown flag"))
        {
            return LimitReasons.Unavailable;
        }

        return null;
    }

    /// <summary>
    /// Parses the JSON stdout of <c>agy usage --json</c>, or null when it is malformed or not a <c>SUCCESS</c> response.
    /// Empty groups or groups without recognized quota buckets return <see cref="LimitReasons.NoLimits"/>.
    /// </summary>
    public static Answer? Parse(string text, DateTimeOffset at)
    {
        if (!AiflowJson.TryParse(text, out var node) || node is not JsonObject json)
        {
            return null;
        }

        if (!string.Equals(JsonRead.AsString(json["status"]), "SUCCESS", StringComparison.Ordinal))
        {
            return null;
        }

        if ((json["command"] as JsonObject)?["data"] is not JsonObject data || data["groups"] is not JsonArray groups)
        {
            return null;
        }

        Dictionary<string, LimitWindowData>? gemini = null;
        Dictionary<string, LimitWindowData>? thirdParty = null;
        foreach (var item in groups)
        {
            if (item is not JsonObject group || group["buckets"] is not JsonArray buckets)
            {
                return null;
            }

            var groupName = JsonRead.AsString(group["name"]) ?? string.Empty;
            var isGemini = groupName.Contains("Gemini", StringComparison.OrdinalIgnoreCase);
            var isThirdParty = groupName.Contains("Claude", StringComparison.OrdinalIgnoreCase)
                || groupName.Contains("GPT", StringComparison.OrdinalIgnoreCase);

            foreach (var b in buckets)
            {
                if (b is not JsonObject bucket)
                {
                    return null;
                }

                var bucketId = JsonRead.AsString(bucket["id"]) ?? string.Empty;
                var bucketGemini = bucketId.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase);
                var bucketThirdParty = bucketId.StartsWith("3p-", StringComparison.OrdinalIgnoreCase);
                bool targetThirdParty;
                if (bucketGemini)
                {
                    targetThirdParty = false;
                }
                else if (bucketThirdParty)
                {
                    targetThirdParty = true;
                }
                else if (isGemini)
                {
                    targetThirdParty = false;
                }
                else if (isThirdParty)
                {
                    targetThirdParty = true;
                }
                else
                {
                    continue;
                }

                var windowId = JsonRead.AsString(bucket["window"]) switch
                {
                    "5h" => "five_hour",
                    "weekly" => "week",
                    _ => null,
                };
                if (windowId is null)
                {
                    continue;
                }

                if (ParseBucket(windowId, bucket) is not { } parsed)
                {
                    return null;
                }

                if (targetThirdParty)
                {
                    thirdParty ??= new Dictionary<string, LimitWindowData>(StringComparer.Ordinal);
                    thirdParty[windowId] = parsed;
                }
                else
                {
                    gemini ??= new Dictionary<string, LimitWindowData>(StringComparer.Ordinal);
                    gemini[windowId] = parsed;
                }
            }
        }

        if (gemini is null && thirdParty is null)
        {
            return new Answer(LimitReasons.NoLimits, [], null, at);
        }

        return new Answer(Ok, Order(Subscriptions.Antigravity, gemini),
            thirdParty is null ? null : Order(Subscriptions.Antigravity3p, thirdParty), at);
    }

    /// <summary>
    /// Extracts the account identity from <c>agy login --status</c> stdout (e.g. <c>Signed in as user@example.com (Google OAuth).</c>
    /// → <c>user@example.com</c>); returns null when no identity is present.
    /// </summary>
    public static string? ParseIdentity(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var idx = line.IndexOf(SignedInPrefix, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                continue;
            }

            var rest = line[(idx + SignedInPrefix.Length)..].Trim();
            var paren = rest.IndexOf('(', StringComparison.Ordinal);
            if (paren >= 0)
            {
                rest = rest[..paren].Trim();
            }

            rest = rest.TrimEnd('.').Trim();
            return rest.Length > 0 ? rest : null;
        }

        return null;
    }

    private static string? ReadIdentity(ServiceSeams seams, string home, string exe)
    {
        try
        {
            var result = seams.Run([exe, "login", "--status"], home, LoginTimeoutSeconds, null);
            return result.ExitCode == 0 ? ParseIdentity(result.Stdout) : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static LimitWindowData? ParseBucket(string windowId, JsonObject bucket)
    {
        if (ClaudeSnapshot.Number(bucket["remaining_fraction"]) is not { } remaining || !double.IsFinite(remaining))
        {
            return null;
        }

        var rawReset = JsonRead.AsString(bucket["reset_time"]);
        DateTimeOffset? resetsAt = null;
        if (rawReset is { Length: > 0 })
        {
            if (Time.ParseIso(rawReset) is not { } parsed)
            {
                return null;
            }

            if (parsed > DateTimeOffset.UnixEpoch)
            {
                resetsAt = parsed;
            }
        }

        if (resetsAt is null)
        {
            return remaining >= 1.0 ? new LimitWindowData(windowId, 0, null, NotStarted: true) : null;
        }

        var used = Math.Clamp((1.0 - remaining) * 100.0, 0.0, 100.0);
        return new LimitWindowData(windowId, used, resetsAt);
    }

    private static IReadOnlyList<LimitWindowData> Order(string provider, Dictionary<string, LimitWindowData>? map) =>
        map is null ? [] : [.. LimitStates.WindowIds(provider).Where(map.ContainsKey).Select(id => map[id])];

    private static bool ContainsAny(string text, params string[] needles) =>
        needles.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase));
}
