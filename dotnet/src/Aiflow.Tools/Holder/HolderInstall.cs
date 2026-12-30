using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Tools.Sessions;

namespace Aiflow.Tools.Holder;

/// <summary>
/// The program <c>takt-holder</c> that holds a session (<see cref="Sessions.HolderCli"/>). A session runs it from a
/// copy under <c>&lt;home&gt;/holder/&lt;key&gt;/</c>, never from the app folder: an update replaces the app folder while
/// holders still run, and a running program cannot be replaced on Windows. The key is the app version; a development
/// build (and a program named by <see cref="Variable"/>) adds a hash of the file, so a rebuilt holder gets a new copy.
/// </summary>
public static class HolderInstall
{
    /// <summary>The variable that names the holder program (a file, or a folder with it) instead of the app folder.</summary>
    public const string Variable = "TAKT_HOLDER";

    /// <summary>Legacy environment variable for <see cref="Variable"/>.</summary>
    public const string LegacyVariable = "AIFLOW_HOLDER";

    /// <summary>The subcommand of <c>takt</c> that runs a .NET CLI plugin adapter inside a holder.</summary>
    public const string CliAdapterCommand = "cli-adapter";

    private static readonly ConcurrentDictionary<(string Path, long Length, DateTime Written), string> Hashes = new();

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>The file name of the program.</summary>
    public static string ExeName => OperatingSystem.IsWindows() ? "takt-holder.exe" : "takt-holder";

    private static string? NamedEnv() =>
        Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } v && !string.IsNullOrWhiteSpace(v) ? v
        : Environment.GetEnvironmentVariable(LegacyVariable) is { Length: > 0 } legacy && !string.IsNullOrWhiteSpace(legacy) ? legacy
        : null;

    /// <summary>The program the app ships: <see cref="Variable"/> (or <see cref="LegacyVariable"/>), else <c>holder/</c> beside the app.</summary>
    public static string Source()
    {
        var named = NamedEnv();
        if (named is not null)
        {
            return Directory.Exists(named) ? Path.Combine(named, ExeName) : named;
        }

        return Path.Combine(AppContext.BaseDirectory, "holder", ExeName);
    }

    /// <summary>
    /// The copy of the program for <paramref name="home"/>, made when it is missing; the error when the app has no holder
    /// or the copy cannot be written.
    /// </summary>
    public static (string? Path, string? Error) Ensure(string home, string? source = null, string? version = null)
    {
        var named = source is null && NamedEnv() is not null;
        source ??= Source();
        if (!File.Exists(source))
        {
            return (null, Lang.L(
                $"нет программы takt-holder ({source}): переустановите Takt или задайте {Variable}",
                $"the takt-holder program is missing ({source}): reinstall Takt or set {Variable}"));
        }

        try
        {
            var key = Key(source, version ?? BuildInfo.Current, named);
            var target = Path.Combine(home, "holder", key, ExeName);
            CopyFile(source, target);
            return (target, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, Lang.L("не удалось скопировать takt-holder: ", "could not copy takt-holder: ") + e.Message);
        }
    }

    /// <summary>
    /// Copies a standalone single-file <c>takt</c> executable into <c>&lt;home&gt;/holder/&lt;key&gt;/</c> so long-lived
    /// session subprocesses (<c>cli-adapter</c>, <c>agent-mcp</c>, <c>agent-host</c>) survive app updates on Windows.
    /// Returns <paramref name="aiflowArgv"/> unchanged for multi-arg commands, framework-dependent builds, missing files,
    /// or on copy failure.
    /// </summary>
    public static IReadOnlyList<string>? EnsureApp(string home, IReadOnlyList<string>? aiflowArgv, string? version = null)
    {
        if (aiflowArgv is not [var exe] || !IsSingleFile(exe))
        {
            return aiflowArgv;
        }

        try
        {
            var key = Key(exe, version ?? BuildInfo.Current);
            var target = Path.Combine(home, "holder", key, Path.GetFileName(exe));
            if (SamePath(exe, target))
            {
                return [target];
            }

            CopyFile(exe, target);
            return [target];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return aiflowArgv;
        }
    }

    /// <summary>
    /// Rewrites <c>launch["adapter_argv"][0]</c> to <paramref name="stagedAiflow"/> when the adapter runs
    /// <see cref="CliAdapterCommand"/> from <paramref name="sourceAiflow"/> or from a missing executable path.
    /// </summary>
    public static void StageAdapterArgv(JsonObject launch, IReadOnlyList<string>? sourceAiflow, IReadOnlyList<string>? stagedAiflow)
    {
        if (stagedAiflow is not [var stagedExe] || launch["adapter_argv"] is not JsonArray argv || argv.Count < 2)
        {
            return;
        }

        if (JsonRead.AsString(argv[1]) != CliAdapterCommand)
        {
            return;
        }

        var currentExe = JsonRead.AsString(argv[0]);
        if (string.IsNullOrEmpty(currentExe) || SamePath(currentExe, stagedExe))
        {
            return;
        }

        if ((sourceAiflow is [var srcExe] && SamePath(currentExe, srcExe)) || !File.Exists(currentExe))
        {
            argv[0] = stagedExe;
        }
    }

    /// <summary>
    /// Removes unused version folders under <c>&lt;home&gt;/holder/</c>, keeping the current holder and app folders and
    /// any folder referenced by non-stopped hosted sessions. Locked folders (still-running processes) are skipped.
    /// </summary>
    public static void Prune(string home, string? currentHolderSource = null, IReadOnlyList<string>? currentAiflow = null, string? version = null)
    {
        var holderRoot = Path.Combine(home, "holder");
        if (!Directory.Exists(holderRoot))
        {
            return;
        }

        var ver = version ?? BuildInfo.Current;
        var keep = new HashSet<string>(PathComparer);

        var holderNamed = currentHolderSource is null && NamedEnv() is not null;
        var holderSource = currentHolderSource ?? Source();
        if (File.Exists(holderSource))
        {
            try
            {
                keep.Add(Key(holderSource, ver, holderNamed));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        var appArgv = currentAiflow ?? AiflowExe.Command();
        if (appArgv is [var appExe] && IsSingleFile(appExe))
        {
            try
            {
                keep.Add(Key(appExe, ver));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        var rootFull = Path.GetFullPath(holderRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        foreach (var r in HostedSessions.All(home))
        {
            if (JsonRead.AsString(r["status"]) == HostedSessions.Stopped)
            {
                continue;
            }

            if (r["launch"] is JsonObject launch)
            {
                if (launch["adapter_argv"] is JsonArray adapterArgv && adapterArgv.Count > 0)
                {
                    KeepIfUnderHolder(JsonRead.AsString(adapterArgv[0]), rootFull, keep);
                }

                if (launch["mcp_servers"] is JsonArray servers)
                {
                    foreach (var item in servers)
                    {
                        if (item is JsonObject server)
                        {
                            KeepIfUnderHolder(JsonRead.AsString(server["command"]), rootFull, keep);
                        }
                    }
                }
            }

            if (r["turn"] is JsonObject turn && turn["argv"] is JsonArray turnArgv && turnArgv.Count > 0)
            {
                KeepIfUnderHolder(JsonRead.AsString(turnArgv[0]), rootFull, keep);
            }
        }

        string[] dirs;
        try
        {
            dirs = Directory.GetDirectories(holderRoot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var dir in dirs)
        {
            var name = Path.GetFileName(dir);
            if (keep.Contains(name))
            {
                continue;
            }

            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // a folder holding a still-running takt-holder or takt process is locked on Windows and skipped
            }
        }
    }

    /// <summary>The folder name of the copy: the version, with a hash of the file for a development build.</summary>
    public static string Key(string source, string version, bool named = false)
    {
        if (!named && !BuildInfo.IsDevVersion(version))
        {
            return version;
        }

        var info = new FileInfo(source);
        var hash = Hashes.GetOrAdd((info.FullName, info.Length, info.LastWriteTimeUtc), k =>
        {
            using var stream = File.OpenRead(k.Path);
            return Convert.ToHexStringLower(SHA256.HashData(stream))[..12];
        });
        return $"{version}-{hash}";
    }

    private static bool IsSingleFile(string exe) =>
        File.Exists(exe)
        && !File.Exists(Path.ChangeExtension(exe, ".dll"))
        && !File.Exists(Path.ChangeExtension(exe, ".deps.json"));

    private static void CopyFile(string source, string target)
    {
        var info = new FileInfo(source);
        if (File.Exists(target) && new FileInfo(target).Length == info.Length)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var tmp = $"{target}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.Copy(source, tmp, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        try
        {
            File.Move(tmp, target, overwrite: true);
        }
        catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && File.Exists(target))
        {
            File.Delete(tmp); // a running process holds the copy that another process made a moment ago: it is as good
        }
    }

    private static bool SamePath(string a, string b)
    {
        if (string.Equals(a, b, PathComparison))
        {
            return true;
        }

        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), PathComparison);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static void KeepIfUnderHolder(string? candidate, string rootFull, HashSet<string> keep)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return;
        }

        string full;
        try
        {
            full = Path.GetFullPath(candidate);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        if (!full.StartsWith(rootFull, PathComparison))
        {
            return;
        }

        var rest = full[rootFull.Length..];
        var sep = rest.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        var folder = sep >= 0 ? rest[..sep] : rest;
        if (folder.Length > 0)
        {
            keep.Add(folder);
        }
    }
}
