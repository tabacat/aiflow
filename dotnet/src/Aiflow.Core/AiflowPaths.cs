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

/// <summary>Structured outcome of <see cref="AiflowPaths.TryMigrateHome"/> including a localized error when deferred.</summary>
public sealed record HomeMigrationOutcome(HomeMigrationResult Result, string? Error = null);

/// <summary>Folders and files of Takt on this machine.</summary>
public static class AiflowPaths
{
    private static readonly TimeSpan StartingHolderTtl = TimeSpan.FromMinutes(15);

    private static readonly HashSet<string> TopLevelTransientFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "service.lock",
        "service.json",
        "service.down",
    };

    private static readonly HashSet<string> DesktopTransientEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        "lockfile",
        "Cache",
        "Code Cache",
        "GPUCache",
        "DawnCache",
        "DawnGraphiteCache",
        "DawnWebGPUCache",
        "GrShaderCache",
        "ShaderCache",
        "Crashpad",
    };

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
    /// set and <c>~/.takt</c> has no real state yet. Falls back to an atomic copy-via-staging when
    /// <see cref="Directory.Move"/> is blocked by external handles and no active <c>takt-holder</c> uses
    /// <paramref name="legacyHome"/>. Returns <see cref="HomeMigrationResult.Deferred"/> with a localized error message
    /// when migration cannot complete so the caller does not initialize an empty <c>~/.takt</c>.
    /// </summary>
    public static HomeMigrationOutcome TryMigrateHome(Action<string>? log = null, Func<string, bool>? stopLegacy = null,
        string? legacyHome = null, string? targetHome = null, string? currentVersion = null,
        Func<long, bool>? pidAlive = null, TimeProvider? clock = null, Action<string, string>? moveDirectory = null)
    {
        if (currentVersion is not null && BuildInfo.IsDevVersion(currentVersion))
        {
            return new HomeMigrationOutcome(HomeMigrationResult.Nothing);
        }

        if (legacyHome is null && targetHome is null && (HasHomeOverride() || BuildInfo.IsDevVersion(currentVersion ?? BuildInfo.Current)))
        {
            return new HomeMigrationOutcome(HomeMigrationResult.Nothing);
        }

        var oldHome = legacyHome ?? LegacyDefaultHome();
        var newHome = targetHome ?? DefaultHome();
        if (!Directory.Exists(oldHome) || string.Equals(Path.GetFullPath(oldHome), Path.GetFullPath(newHome),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return new HomeMigrationOutcome(HomeMigrationResult.Nothing);
        }

        var targetHasPreMigrationArtifacts = false;
        if (Directory.Exists(newHome))
        {
            var entries = Directory.EnumerateFileSystemEntries(newHome).ToList();
            if (entries.Any(e => !IsPreMigrationArtifact(e)))
            {
                return new HomeMigrationOutcome(HomeMigrationResult.Nothing);
            }

            targetHasPreMigrationArtifacts = true;
        }

        var lang = ResolveMigrationLang(oldHome);
        string Msg(string ru, string en) => lang == Lang.English ? en : ru;

        HomeMigrationOutcome Defer(string error)
        {
            log?.Invoke(error);
            AppendMigrationLog(oldHome, error);
            return new HomeMigrationOutcome(HomeMigrationResult.Deferred, error);
        }

        var stopped = stopLegacy is not null
            ? stopLegacy(oldHome)
            : ServiceInstance.StopLegacy(oldHome);
        if (!stopped)
        {
            return Defer(Msg(
                $"Не удалось перенести данные из {oldHome} в {newHome}: старая служба aiflow всё ещё работает. Остановите её и повторите запуск.",
                $"Could not migrate data from {oldHome} to {newHome}: the legacy aiflow service is still running. Stop it and retry."));
        }

        if (targetHasPreMigrationArtifacts && Directory.Exists(newHome))
        {
            try
            {
                Directory.Delete(newHome, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Defer(Msg(
                    $"Не удалось очистить {newHome} перед переносом данных из {oldHome}: закройте все окна Takt и повторите запуск ({e.Message}).",
                    $"Could not clear {newHome} before migrating data from {oldHome}: close all Takt windows and retry ({e.Message})."));
            }
        }

        var move = moveDirectory ?? Directory.Move;
        var isAlive = pidAlive ?? ProcessInfo.PidAlive;
        var now = (clock ?? TimeProvider.System).GetUtcNow();

        try
        {
            move(oldHome, newHome);
            RewriteHostedSessionPaths(newHome, oldHome, newHome);
            log?.Invoke($"Migrated home directory: {oldHome} -> {newHome}");
            return new HomeMigrationOutcome(HomeMigrationResult.Moved);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (HasActiveHostedHolders(oldHome, isAlive, now))
            {
                return Defer(Msg(
                    $"Не удалось перенести данные из {oldHome} в {newHome}: активны сессии takt-holder. Дождитесь их завершения или остановите их и повторите запуск.",
                    $"Could not migrate data from {oldHome} to {newHome}: active takt-holder sessions are still running. Wait for them to finish or stop them and retry."));
            }

            return TryCopyViaStaging(oldHome, newHome, isAlive, log, Msg, Defer, e);
        }
    }

    /// <summary>
    /// Moves <c>~/.aiflow</c> to <c>~/.takt</c> on first start when no <c>TAKT_HOME</c>/<c>AIFLOW_HOME</c> override is
    /// set and <c>~/.takt</c> has no state yet. Returns <see cref="HomeMigrationResult.Deferred"/> if the legacy
    /// service could not be stopped or files are locked so the caller does not initialize an empty <c>~/.takt</c> and
    /// orphan <c>~/.aiflow</c>.
    /// </summary>
    public static HomeMigrationResult TryMigrateHomeIfNeeded(Action<string>? log = null, Func<string, bool>? stopLegacy = null,
        string? legacyHome = null, string? targetHome = null, string? currentVersion = null) =>
        TryMigrateHome(log, stopLegacy, legacyHome, targetHome, currentVersion).Result;

    /// <summary>Convenience wrapper returning true when <see cref="TryMigrateHomeIfNeeded"/> moved the home folder.</summary>
    public static bool MigrateHomeIfNeeded(Action<string>? log = null, Func<string, bool>? stopLegacy = null,
        string? legacyHome = null, string? targetHome = null, string? currentVersion = null) =>
        TryMigrateHomeIfNeeded(log, stopLegacy, legacyHome, targetHome, currentVersion) == HomeMigrationResult.Moved;

    /// <summary>Appends a migration diagnostic line to <c>&lt;oldHome&gt;/service.log</c> best-effort.</summary>
    public static void AppendMigrationLog(string oldHome, string message)
    {
        try
        {
            if (!Directory.Exists(oldHome))
            {
                return;
            }

            var logPath = Path.Combine(oldHome, "service.log");
            File.AppendAllText(logPath, $"[{DateTimeOffset.UtcNow:O}] {message}\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // best-effort logging only
        }
    }

    /// <summary>
    /// Returns true if any hosted session record under <c>&lt;home&gt;/sessions/hosted/*.json</c> has an active
    /// <c>holder.pid</c> or a fresh (&lt; 15 min) <c>starting.pid</c>. Root <c>pid</c> alone is ignored because it
    /// persists after clean holder exit.
    /// </summary>
    internal static bool HasActiveHostedHolders(string home, Func<long, bool> pidAlive, DateTimeOffset now)
    {
        var hostedDir = Path.Combine(home, "sessions", "hosted");
        if (!Directory.Exists(hostedDir))
        {
            return false;
        }

        foreach (var file in Directory.EnumerateFiles(hostedDir, "*.json"))
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (JsonNode.Parse(stream) is not JsonObject obj)
                {
                    continue;
                }

                if (obj["holder"] is JsonObject holder
                    && (JsonRead.Int(holder["pid"]) ?? 0) is var holderPid and > 0
                    && pidAlive(holderPid))
                {
                    return true;
                }

                if (obj["starting"] is JsonObject starting
                    && (JsonRead.Int(starting["pid"]) ?? 0) is var startingPid and > 0
                    && pidAlive(startingPid)
                    && TryParseTimestamp(JsonRead.Truthy(starting["at"]) ? JsonRead.Str(starting["at"]) : null) is { } startedAt
                    && (now - startedAt) < StartingHolderTtl)
                {
                    return true;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // ignore unreadable or non-JSON files
            }
        }

        return false;
    }

    private static DateTimeOffset? TryParseTimestamp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (Time.ParseIso(value) is { } parsed)
        {
            return parsed;
        }

        return DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var dto)
            ? dto
            : null;
    }

    private static bool IsPreMigrationArtifact(string entryPath)
    {
        var name = Path.GetFileName(entryPath);
        if (Directory.Exists(entryPath))
        {
            return string.Equals(name, "desktop", StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(name, "takt-toast.ico", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveMigrationLang(string oldHome)
    {
        var env = (Environment.GetEnvironmentVariable("TAKT_LANG")
            ?? Environment.GetEnvironmentVariable("AIFLOW_LANG")
            ?? string.Empty).Trim().ToLowerInvariant();
        if (Lang.All.Contains(env))
        {
            return env;
        }

        var oldConfig = Path.Combine(oldHome, "config.json");
        try
        {
            if (File.Exists(oldConfig))
            {
                using var stream = new FileStream(oldConfig, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var document = JsonDocument.Parse(stream);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("lang", out var prop)
                    && prop.ValueKind == JsonValueKind.String)
                {
                    var value = prop.GetString()!.Trim().ToLowerInvariant();
                    if (Lang.All.Contains(value))
                    {
                        return value;
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return Lang.English;
    }

    private static HomeMigrationOutcome TryCopyViaStaging(string oldHome, string newHome, Func<long, bool> pidAlive,
        Action<string>? log, Func<string, string, string> msg, Func<string, HomeMigrationOutcome> defer, Exception moveError)
    {
        var newFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(newHome));
        var parentDir = Path.GetDirectoryName(newFull);
        if (string.IsNullOrEmpty(parentDir))
        {
            return defer(msg(
                $"Не удалось перенести данные из {oldHome} в {newHome}: файлы заняты другим процессом. Закройте программы, использующие {oldHome}, и повторите запуск ({moveError.Message}).",
                $"Could not migrate data from {oldHome} to {newHome}: files are locked by another process. Close programs using {oldHome} and retry ({moveError.Message})."));
        }

        var stagingPrefix = Path.GetFileName(newFull) + ".migrating.";
        CleanupStaleStagingDirs(parentDir, stagingPrefix, pidAlive);

        var staging = Path.Combine(parentDir, $"{stagingPrefix}{Environment.ProcessId}.{Guid.NewGuid():N}");
        try
        {
            CopyDirectoryForMigration(oldHome, staging, oldHome);
            RewriteHostedSessionPaths(staging, oldHome, newHome);
            Directory.Move(staging, newHome);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TryDeleteBestEffort(staging);
            return defer(msg(
                $"Не удалось перенести данные из {oldHome} в {newHome}: файлы заняты другим процессом. Закройте программы, использующие {oldHome}, и повторите запуск ({e.Message}).",
                $"Could not migrate data from {oldHome} to {newHome}: files are locked by another process. Close programs using {oldHome} and retry ({e.Message})."));
        }

        TryDeleteBestEffort(oldHome);
        log?.Invoke($"Migrated home directory via copy fallback: {oldHome} -> {newHome}");
        return new HomeMigrationOutcome(HomeMigrationResult.Moved);
    }

    private static void CleanupStaleStagingDirs(string parentDir, string stagingPrefix, Func<long, bool> pidAlive)
    {
        try
        {
            if (!Directory.Exists(parentDir))
            {
                return;
            }

            foreach (var dir in Directory.EnumerateDirectories(parentDir, stagingPrefix + "*"))
            {
                var name = Path.GetFileName(dir);
                if (!name.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var suffix = name[stagingPrefix.Length..];
                var dot = suffix.IndexOf('.');
                if (dot <= 0)
                {
                    continue;
                }

                var pidPart = suffix[..dot];
                var guidPart = suffix[(dot + 1)..];
                if (!long.TryParse(pidPart, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var pid)
                    || pid <= 0
                    || guidPart.Length != 32
                    || !Guid.TryParseExact(guidPart, "N", out _))
                {
                    continue;
                }

                if (pidAlive(pid))
                {
                    continue;
                }

                TryDeleteBestEffort(dir);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void CopyDirectoryForMigration(string sourceDir, string destDir, string rootSource)
    {
        Directory.CreateDirectory(destDir);

        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var rel = Path.GetRelativePath(rootSource, file);
            if (IsTransientFile(rel))
            {
                continue;
            }

            var target = Path.Combine(destDir, Path.GetFileName(file));
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            var rel = Path.GetRelativePath(rootSource, subDir);
            if (IsTransientDirectory(rel))
            {
                continue;
            }

            CopyDirectoryForMigration(subDir, Path.Combine(destDir, Path.GetFileName(subDir)), rootSource);
        }
    }

    private static bool IsTransientFile(string relativePath)
    {
        var parts = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1 && TopLevelTransientFiles.Contains(parts[0]))
        {
            return true;
        }

        if (parts.Length == 3
            && string.Equals(parts[0], "sessions", StringComparison.OrdinalIgnoreCase)
            && string.Equals(parts[1], "hosted", StringComparison.OrdinalIgnoreCase)
            && parts[2].EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (parts.Length >= 2
            && string.Equals(parts[0], "desktop", StringComparison.OrdinalIgnoreCase)
            && parts.Skip(1).Any(p => DesktopTransientEntries.Contains(p)))
        {
            return true;
        }

        return false;
    }

    private static bool IsTransientDirectory(string relativePath)
    {
        var parts = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2
            && string.Equals(parts[0], "desktop", StringComparison.OrdinalIgnoreCase)
            && parts.Skip(1).Any(p => DesktopTransientEntries.Contains(p));
    }

    private static void TryDeleteBestEffort(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }

            foreach (var subDir in Directory.EnumerateDirectories(dir))
            {
                TryDeleteBestEffort(subDir);
            }

            Directory.Delete(dir, recursive: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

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
