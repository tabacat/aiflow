using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Aiflow.Core;

/// <summary>
/// Cross-platform <c>PATH</c> shim for <c>gh_account</c> in hosted and holder CLI sessions: writes thin wrappers into
/// <c>&lt;jobDir&gt;/bin</c> that delegate to <c>takt gh-shim</c>, which resolves the token on the fly from the real
/// <c>gh</c> binary without ever persisting any token on disk.
/// </summary>
public static class GhShim
{
    /// <summary>The hidden subcommand of <c>takt</c> invoked by generated shims.</summary>
    public const string Command = "gh-shim";

    /// <summary>Marker comment written into every generated shim so <see cref="IsShim"/> can skip it.</summary>
    public const string Marker = "takt-gh-shim";

    /// <summary>Legacy marker comment from before the rename to Takt.</summary>
    public const string LegacyMarker = "aiflow-gh-shim";

    /// <summary>Subfolder inside a session's job directory where shims live.</summary>
    public const string BinDirName = "bin";

    private const long MaxShimBytes = 4096;
    private const int TokenTimeoutSeconds = 30;
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>The <c>bin</c> folder of a session's job directory.</summary>
    public static string BinDir(string jobDir) => Path.Combine(jobDir, BinDirName);

    /// <summary>
    /// Whether <paramref name="path"/> is a small shim file written by <see cref="GhShim"/>. Checks file size before
    /// reading so native <c>gh</c> binaries are never read.
    /// </summary>
    public static bool IsShim(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxShimBytes)
            {
                return false;
            }

            var text = File.ReadAllText(path, Utf8NoBom);
            return text.Contains(Marker, StringComparison.Ordinal) || text.Contains(LegacyMarker, StringComparison.Ordinal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Writes (or cleans up) the <c>gh</c> shim files in <c>&lt;jobDir&gt;/bin</c> for the project's <c>gh_account</c>.
    /// Returns the <c>bin</c> directory when shims were written, or null when <c>gh_account</c> is unset/invalid or
    /// <paramref name="aiflow"/> is unavailable.
    /// </summary>
    public static string? Prepare(string jobDir, string? cwd, IReadOnlyList<string>? aiflow)
    {
        var login = GhAccount.For(cwd);
        if (login.Length == 0 || aiflow is null || aiflow.Count == 0)
        {
            Clean(jobDir);
            return null;
        }

        return Write(jobDir, login, aiflow);
    }

    /// <summary>Writes the <c>gh</c> shim files in <c>&lt;jobDir&gt;/bin</c> for <paramref name="login"/>.</summary>
    public static string Write(string jobDir, string login, IReadOnlyList<string> aiflow, bool? windows = null)
    {
        var isWindows = windows ?? OperatingSystem.IsWindows();
        var binDir = Path.TrimEndingDirectorySeparator(BinDir(jobDir));
        Directory.CreateDirectory(binDir);

        var shPath = Path.Combine(binDir, "gh");
        File.WriteAllText(shPath, PosixScript(aiflow, login, binDir), Utf8NoBom);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(shPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        var cmdPath = Path.Combine(binDir, "gh.cmd");
        if (isWindows)
        {
            File.WriteAllText(cmdPath, CmdScript(aiflow, login, binDir), Utf8NoBom);
        }
        else if (File.Exists(cmdPath))
        {
            File.Delete(cmdPath);
        }

        return binDir;
    }

    /// <summary>Removes generated <c>gh</c> shim files from <c>&lt;jobDir&gt;/bin</c>, if present.</summary>
    public static void Clean(string jobDir)
    {
        var binDir = BinDir(jobDir);
        foreach (var name in new[] { "gh", "gh.cmd" })
        {
            var file = Path.Combine(binDir, name);
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    /// <summary>
    /// Prepends <paramref name="binDir"/> to <paramref name="currentPath"/>, removing any prior occurrences of
    /// <paramref name="binDir"/> (case-insensitive and slash-normalized on Windows).
    /// </summary>
    public static string PrependPath(string? currentPath, string binDir, char? separator = null, bool? windows = null)
    {
        var isWindows = windows ?? OperatingSystem.IsWindows();
        var sep = separator ?? (isWindows ? ';' : ':');
        var cleanBin = Path.TrimEndingDirectorySeparator(binDir);
        var binKey = NormalizeDir(cleanBin, isWindows);
        var parts = new List<string> { cleanBin };
        foreach (var part in (currentPath ?? string.Empty).Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (trimmed.Length == 0 || NormalizeDir(trimmed, isWindows) == binKey)
            {
                continue;
            }

            parts.Add(part);
        }

        return string.Join(sep, parts);
    }

    /// <summary>Removes <paramref name="dir"/> from <paramref name="currentPath"/>.</summary>
    public static string RemoveFromPath(string? currentPath, string? dir, char? separator = null, bool? windows = null)
    {
        if (string.IsNullOrEmpty(currentPath) || string.IsNullOrEmpty(dir))
        {
            return currentPath ?? string.Empty;
        }

        var isWindows = windows ?? OperatingSystem.IsWindows();
        var sep = separator ?? (isWindows ? ';' : ':');
        var target = NormalizeDir(dir, isWindows);
        return string.Join(sep, currentPath.Split(sep, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => NormalizeDir(p.Trim(), isWindows) != target));
    }

    /// <summary>The POSIX <c>/bin/sh</c> shim content (LF line endings).</summary>
    public static string PosixScript(IReadOnlyList<string> aiflow, string login, string binDir)
    {
        var argv = aiflow.Concat([Command, "--user", login, "--shim-dir", binDir]).Select(QuotePosix);
        return $"#!/bin/sh\n# {Marker}\nexec {string.Join(' ', argv)} -- \"$@\"\n";
    }

    /// <summary>The Windows <c>gh.cmd</c> shim content (CRLF line endings; no <c>gh.ps1</c>).</summary>
    public static string CmdScript(IReadOnlyList<string> aiflow, string login, string binDir)
    {
        var argv = aiflow.Concat([Command, "--user", login, "--shim-dir", binDir]).Select(QuoteCmdFileArg);
        return $"@echo off\r\nrem {Marker}\r\n{string.Join(' ', argv)} -- %*\r\nexit /b %ERRORLEVEL%\r\n";
    }

    /// <summary>
    /// Finds the real <c>gh</c> executable on <paramref name="path"/>, skipping <paramref name="shimDir"/> and any file
    /// identified by <see cref="IsShim"/>. On Windows, falls back to User and Machine registry <c>PATH</c> when
    /// <paramref name="includeRegistryFallback"/> is true.
    /// </summary>
    public static string? FindRealGh(string? path, string? shimDir = null, bool includeRegistryFallback = true)
    {
        if (FindRealGhIn(path, shimDir) is { } found)
        {
            return found;
        }

        if (includeRegistryFallback && OperatingSystem.IsWindows())
        {
            foreach (var target in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
            {
                var raw = Environment.GetEnvironmentVariable("PATH", target);
                if (raw is { Length: > 0 } && FindRealGhIn(Environment.ExpandEnvironmentVariables(raw), shimDir) is { } fromRegistry)
                {
                    return fromRegistry;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Whether <paramref name="ghArgs"/> should pass straight through to the real <c>gh</c> without overriding
    /// <c>GH_TOKEN</c> (<c>auth login|logout|switch|refresh</c>, or <c>auth token</c> with <c>--user</c>/<c>-u</c>).
    /// </summary>
    public static bool ShouldPassThrough(IReadOnlyList<string> ghArgs)
    {
        if (ghArgs.Count < 2 || !string.Equals(ghArgs[0], "auth", StringComparison.Ordinal))
        {
            return false;
        }

        if (ghArgs[1] is "login" or "logout" or "switch" or "refresh")
        {
            return true;
        }

        return ghArgs[1] == "token" && ghArgs.Skip(2).Any(a =>
            a is "--user" or "-u"
            || a.StartsWith("--user=", StringComparison.Ordinal)
            || (a.StartsWith("-u", StringComparison.Ordinal) && a.Length > 2));
    }

    /// <summary>
    /// Runs <c>aiflow gh-shim --user &lt;login&gt; [--shim-dir &lt;dir&gt;] -- &lt;gh-args...&gt;</c>.
    /// Optional delegates allow unit tests to intercept discovery, token lookup, and execution without spawning real <c>gh</c>.
    /// </summary>
    public static int Run(
        IReadOnlyList<string> args,
        TextWriter stderr,
        Func<string, string?>? getEnv = null,
        Func<string?, string?, string?>? findRealGh = null,
        Func<string, string, IReadOnlyDictionary<string, string>, (int ExitCode, string Stdout)>? fetchToken = null,
        Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>, int>? execGh = null)
    {
        if (!TryParseArgs(args, out var login, out var shimDir, out var ghArgs))
        {
            stderr.Write("takt: usage: takt gh-shim --user <login> [--shim-dir <dir>] -- <gh-args...>\n");
            return 1;
        }

        if (!GhAccount.LoginRegex().IsMatch(login))
        {
            stderr.Write(Lang.L($"takt: некорректный gh_account «{login}»", $"takt: invalid gh_account '{login}'") + "\n");
            return 1;
        }

        getEnv ??= Environment.GetEnvironmentVariable;
        var currentPath = getEnv("PATH");
        var realGh = (findRealGh ?? ((p, d) => FindRealGh(p, d)))(currentPath, shimDir);
        if (string.IsNullOrEmpty(realGh))
        {
            stderr.Write(Lang.L("takt: 'gh' не найден в PATH", "takt: 'gh' not found in PATH") + "\n");
            return 1;
        }

        var childEnv = GhAccount.CurrentEnvironment();
        if (shimDir is { Length: > 0 })
        {
            var pathKey = childEnv.Keys.FirstOrDefault(k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase)) ?? "PATH";
            childEnv[pathKey] = RemoveFromPath(currentPath, shimDir);
        }

        execGh ??= ExecRealGh;
        var existingToken = getEnv("GH_TOKEN");
        if (!string.IsNullOrEmpty(existingToken) || ShouldPassThrough(ghArgs))
        {
            if (!string.IsNullOrEmpty(existingToken))
            {
                childEnv["GH_TOKEN"] = existingToken;
            }

            return execGh(realGh, ghArgs, childEnv);
        }

        var tokenEnv = new Dictionary<string, string>(childEnv, childEnv.Comparer);
        tokenEnv.Remove("GH_TOKEN");
        var (tokenExit, tokenStdout) = (fetchToken ?? FetchToken)(realGh, login, tokenEnv);
        var token = tokenExit == 0 ? tokenStdout.Trim() : string.Empty;
        if (token.Length == 0)
        {
            stderr.Write(GhAccount.NotSignedInError(login) + "\n");
            return 1;
        }

        childEnv["GH_TOKEN"] = token;
        return execGh(realGh, ghArgs, childEnv);
    }

    private static bool TryParseArgs(IReadOnlyList<string> args, out string login, out string? shimDir, out IReadOnlyList<string> ghArgs)
    {
        login = string.Empty;
        shimDir = null;
        ghArgs = [];
        var i = 0;
        while (i < args.Count)
        {
            var arg = args[i];
            if (arg == "--")
            {
                ghArgs = [.. args.Skip(i + 1)];
                return login.Length > 0;
            }

            if (arg == "--user" && i + 1 < args.Count)
            {
                login = args[i + 1];
                i += 2;
                continue;
            }

            if (arg == "--shim-dir" && i + 1 < args.Count)
            {
                shimDir = args[i + 1];
                i += 2;
                continue;
            }

            return false;
        }

        return false;
    }

    private static string? FindRealGhIn(string? path, string? shimDir)
    {
        var isWindows = OperatingSystem.IsWindows();
        var skipDir = shimDir is { Length: > 0 } ? NormalizeDir(shimDir, isWindows) : null;
        var candidates = new List<string>();
        if (isWindows)
        {
            var exts = (Environment.GetEnvironmentVariable("PATHEXT") is { Length: > 0 } pathext ? pathext : ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries);
            candidates.AddRange(exts.Select(e => "gh" + e));
        }
        else
        {
            candidates.Add("gh");
        }

        var dirs = (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in dirs)
        {
            if (skipDir is not null && NormalizeDir(dir.Trim(), isWindows) == skipDir)
            {
                continue;
            }

            foreach (var candidate in candidates)
            {
                var full = Path.Combine(dir, candidate);
                if (IsProgram(full) && !IsShim(full))
                {
                    return full;
                }
            }
        }

        return null;
    }

    private static (int ExitCode, string Stdout) FetchToken(string realGh, string login, IReadOnlyDictionary<string, string> env)
    {
        string[] args = ["auth", "token", "--hostname", "github.com", "--user", login];
        var info = BuildStartInfo(realGh, args, env, capture: true);
        Process process;
        try
        {
            process = Process.Start(info) ?? throw new FileNotFoundException(realGh, realGh);
        }
        catch (Exception e) when (e is Win32Exception or FileNotFoundException or IOException)
        {
            return (1, string.Empty);
        }

        using (process)
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(TokenTimeoutSeconds)))
            {
                ProcessRunner.KillTree(process);
                return (1, string.Empty);
            }

            Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(5));
            return (process.ExitCode, stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty);
        }
    }

    private static int ExecRealGh(string realGh, IReadOnlyList<string> ghArgs, IReadOnlyDictionary<string, string> env)
    {
        var info = BuildStartInfo(realGh, ghArgs, env, capture: false);
        Process process;
        try
        {
            process = Process.Start(info) ?? throw new FileNotFoundException(realGh, realGh);
        }
        catch (Exception e) when (e is Win32Exception or FileNotFoundException or IOException)
        {
            return 1;
        }

        using (process)
        {
            process.WaitForExit();
            return process.ExitCode;
        }
    }

    private static ProcessStartInfo BuildStartInfo(string realGh, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> env, bool capture)
    {
        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = capture,
            RedirectStandardInput = capture,
            RedirectStandardOutput = capture,
            RedirectStandardError = capture,
        };
        if (capture)
        {
            info.StandardOutputEncoding = Utf8NoBom;
            info.StandardErrorEncoding = Utf8NoBom;
            info.StandardInputEncoding = Utf8NoBom;
        }

        if (OperatingSystem.IsWindows() && IsBatchFile(realGh))
        {
            info.FileName = Environment.GetEnvironmentVariable("COMSPEC") is { Length: > 0 } comspec ? comspec : "cmd.exe";
            info.Arguments = "/d /s /c \"" + FormatBatchCommand(realGh, args) + "\"";
        }
        else
        {
            info.FileName = realGh;
            foreach (var arg in args)
            {
                info.ArgumentList.Add(arg);
            }
        }

        info.Environment.Clear();
        foreach (var (key, value) in env)
        {
            info.Environment[key] = value;
        }

        return info;
    }

    private static bool IsBatchFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".cmd" or ".bat";

    private static string FormatBatchCommand(string exe, IReadOnlyList<string> args) =>
        string.Join(' ', args.Prepend(exe).Select(QuoteBatchArg));

    private static string QuoteBatchArg(string arg)
    {
        var sb = new StringBuilder(arg.Length + 2);
        sb.Append('"');
        var backslashes = 0;
        foreach (var ch in arg)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }

                sb.Append(ch);
            }
        }

        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }

        sb.Append('"');
        return sb.ToString();
    }

    private static string QuotePosix(string arg) => "'" + arg.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string QuoteCmdFileArg(string arg) => "\"" + arg.Replace("%", "%%", StringComparison.Ordinal) + "\"";

    private static string NormalizeDir(string dir, bool isWindows)
    {
        string full;
        try
        {
            full = Path.GetFullPath(dir);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            full = dir;
        }

        full = full.TrimEnd('\\', '/');
        return isWindows ? full.Replace('/', '\\').ToLowerInvariant() : full;
    }

    private static bool IsProgram(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        return (File.GetUnixFileMode(path) & execute) != 0;
    }
}
