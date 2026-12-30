using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aiflow.Core;

/// <summary>Outcome of attempting to move legacy <c>~/.aiflow</c> to <c>~/.takt</c>.</summary>
public enum HomeMigrationResult
{
    /// <summary>Nothing to migrate (already migrated, no legacy home, env override, or dev build).</summary>
    Nothing,

    /// <summary>Legacy home was moved to the new location and hosted session paths were rewritten.</summary>
    Moved,

    /// <summary>Migration could not complete yet (legacy service still running or files locked); caller must not initialize the new home.</summary>
    Deferred,
}

/// <summary>Folders and files of Takt on this machine.</summary>
public static class AiflowPaths
{
    /// <summary>Default home directory name under the user profile.</summary>
    public const string DefaultDirName = ".takt";

    /// <summary>Legacy home directory name migrated automatically when no env override is set.</summary>
    public const string LegacyDirName = ".aiflow";

    /// <summary>True when either <c>TAKT_HOME</c> or <c>AIFLOW_HOME</c> is set.</summary>
    public static bool HasHomeOverride() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TAKT_HOME"))
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AIFLOW_HOME"));

    /// <summary>The default Takt home (<c>~/.takt</c>).</summary>
    public static string DefaultHome() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), DefaultDirName);

    /// <summary>The legacy aiflow home (<c>~/.aiflow</c>).</summary>
    public static string LegacyDefaultHome() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), LegacyDirName);

    /// <summary>The Takt home: <c>TAKT_HOME</c>, fallback <c>AIFLOW_HOME</c>, else <c>~/.takt</c>.</summary>
    public static string Home()
    {
        var configured = Environment.GetEnvironmentVariable("TAKT_HOME");
        if (string.IsNullOrEmpty(configured))
        {
            configured = Environment.GetEnvironmentVariable("AIFLOW_HOME");
        }

        return string.IsNullOrEmpty(configured) ? DefaultHome() : configured;
    }

    /// <summary>
    /// Moves <c>~/.aiflow</c> to <c>~/.takt</c> on first start when no <c>TAKT_HOME</c>/<c>AIFLOW_HOME</c> override is
    /// set and <c>~/.takt</c> has no state yet. Returns <see cref="HomeMigrationResult.Deferred"/> if the legacy
    /// service could not be stopped or files are locked so the caller does not initialize an empty <c>~/.takt</c> and
    /// orphan <c>~/.aiflow</c>.
    /// </summary>
    public static HomeMigrationResult TryMigrateHomeIfNeeded(Action<string>? log = null, Func<string, bool>? stopLegacy = null,
        string? legacyHome = null, string? targetHome = null, string? currentVersion = null)
    {
        if (currentVersion is not null && BuildInfo.IsDevVersion(currentVersion))
        {
            return HomeMigrationResult.Nothing;
        }

        if (legacyHome is null && targetHome is null && (HasHomeOverride() || BuildInfo.IsDevVersion(currentVersion ?? BuildInfo.Current)))
        {
            return HomeMigrationResult.Nothing;
        }

        var oldHome = legacyHome ?? LegacyDefaultHome();
        var newHome = targetHome ?? DefaultHome();
        if (!Directory.Exists(oldHome) || string.Equals(Path.GetFullPath(oldHome), Path.GetFullPath(newHome),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return HomeMigrationResult.Nothing;
        }

        if (Directory.Exists(newHome))
        {
            var entries = Directory.EnumerateFileSystemEntries(newHome).ToList();
            if (entries.Any(e => !string.Equals(Path.GetFileName(e), "takt-toast.ico", StringComparison.OrdinalIgnoreCase)
                || Directory.Exists(e)))
            {
                return HomeMigrationResult.Nothing;
            }

            try
            {
                Directory.Delete(newHome, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"Home migration deferred: could not remove empty {newHome}: {e.Message}");
                return HomeMigrationResult.Deferred;
            }
        }

        var stopped = stopLegacy is not null
            ? stopLegacy(oldHome)
            : ServiceInstance.StopLegacy(oldHome);
        if (!stopped)
        {
            log?.Invoke($"Home migration deferred: legacy aiflow service on {oldHome} is still running.");
            return HomeMigrationResult.Deferred;
        }

        try
        {
            Directory.Move(oldHome, newHome);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Home migration deferred: could not move {oldHome} to {newHome} (files may be in use by a running holder): {e.Message}");
            return HomeMigrationResult.Deferred;
        }

        RewriteHostedSessionPaths(newHome, oldHome, newHome);
        log?.Invoke($"Migrated home directory: {oldHome} -> {newHome}");
        return HomeMigrationResult.Moved;
    }

    /// <summary>Convenience wrapper returning true when <see cref="TryMigrateHomeIfNeeded"/> moved the home folder.</summary>
    public static bool MigrateHomeIfNeeded(Action<string>? log = null, Func<string, bool>? stopLegacy = null,
        string? legacyHome = null, string? targetHome = null, string? currentVersion = null) =>
        TryMigrateHomeIfNeeded(log, stopLegacy, legacyHome, targetHome, currentVersion) == HomeMigrationResult.Moved;

    /// <summary>Rewrites cached <paramref name="oldHome"/> prefixes inside <c>sessions/hosted/*.json</c> to <paramref name="newHome"/>.</summary>
    public static int RewriteHostedSessionPaths(string home, string oldHome, string newHome)
    {
        var hostedDir = Path.Combine(home, "sessions", "hosted");
        if (!Directory.Exists(hostedDir))
        {
            return 0;
        }

        var oldFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldHome));
        var newFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(newHome));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var updated = 0;

        foreach (var file in Directory.EnumerateFiles(hostedDir, "*.json"))
        {
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(file));
                if (node is null || !RewriteNode(node, oldFull, newFull, comparison))
                {
                    continue;
                }

                File.WriteAllText(file, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                updated++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // leave unreadable or non-JSON files untouched
            }
        }

        return updated;
    }

    private static bool RewriteNode(JsonNode node, string oldFull, string newFull, StringComparison comparison)
    {
        var changed = false;
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(kv => kv.Key).ToList())
                {
                    var child = obj[key];
                    if (child is JsonValue val && val.TryGetValue<string>(out var s) && TryReplacePrefix(s, oldFull, newFull, comparison, out var replaced))
                    {
                        obj[key] = replaced;
                        changed = true;
                    }
                    else if (child is not null && RewriteNode(child, oldFull, newFull, comparison))
                    {
                        changed = true;
                    }
                }

                break;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    var child = arr[i];
                    if (child is JsonValue val && val.TryGetValue<string>(out var s) && TryReplacePrefix(s, oldFull, newFull, comparison, out var replaced))
                    {
                        arr[i] = replaced;
                        changed = true;
                    }
                    else if (child is not null && RewriteNode(child, oldFull, newFull, comparison))
                    {
                        changed = true;
                    }
                }

                break;
        }

        return changed;
    }

    private static bool TryReplacePrefix(string value, string oldPrefix, string newPrefix, StringComparison comparison, out string replaced)
    {
        if (value.StartsWith(oldPrefix, comparison)
            && (value.Length == oldPrefix.Length || value[oldPrefix.Length] is '\\' or '/'))
        {
            replaced = newPrefix + value[oldPrefix.Length..];
            return true;
        }

        var oldSlash = oldPrefix.Replace('\\', '/');
        var newSlash = newPrefix.Replace('\\', '/');
        if (!string.Equals(oldSlash, oldPrefix, StringComparison.Ordinal)
            && value.StartsWith(oldSlash, comparison)
            && (value.Length == oldSlash.Length || value[oldSlash.Length] is '/' or '\\'))
        {
            replaced = newSlash + value[oldSlash.Length..];
            return true;
        }

        replaced = value;
        return false;
    }

    /// <summary>
    /// Inboxes of running sessions. The plugin hook takes the file <c>&lt;session_id&gt;.json</c> and moves it to
    /// <c>inbox-delivered</c>, where the monitor sees the delivery.
    /// </summary>
    public static (string Inbox, string Delivered) InboxDirs()
    {
        var home = Home();
        return (Path.Combine(home, "inbox"), Path.Combine(home, "inbox-delivered"));
    }

    /// <summary>The worker agent instructions, as a file of this app version (<see cref="AppFiles.FilePath"/>).</summary>
    public static string WorkerMd() => AppFiles.FilePath(AppFiles.Worker);

    /// <summary>The planner's instructions for a complex task, as a file of this app version.</summary>
    public static string PlannerPlanMd() => AppFiles.FilePath(AppFiles.PlannerPlan);

    /// <summary>The planner's instructions for a question or an idea, as a file of this app version.</summary>
    public static string PlannerTalkMd() => AppFiles.FilePath(AppFiles.PlannerTalk);
}
