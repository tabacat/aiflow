using System.Diagnostics;
using System.Text;
using Aiflow.Core;

namespace Aiflow.Tests;

/// <summary>
/// End-to-end tests of generated <see cref="GhShim"/> wrappers invoking real <c>dotnet Aiflow.dll gh-shim</c> from
/// Windows PowerShell, Windows <c>cmd.exe</c>, Windows Git Bash, and Unix <c>sh</c>/<c>bash</c>.
/// </summary>
public sealed class GhShimCliTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), $"aiflow-ghshim-cli-{Guid.NewGuid():N}");
    private readonly string _realDir;
    private readonly IReadOnlyList<string> _aiflowCmd;

    public GhShimCliTests()
    {
        Directory.CreateDirectory(_tmp);
        _realDir = Path.Combine(_tmp, "real");
        Directory.CreateDirectory(_realDir);
        _aiflowCmd = ["dotnet", typeof(Cli).Assembly.Location];
        WriteFakeGh(_realDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tmp, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [SkippableFact]
    public void WindowsCmdRunsShimWithTokenSpecialCharsErrorExplicitTokenAndExitCode()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only cmd.exe test");

        var goodBin = GhShim.Write(Path.Combine(_tmp, "good.job"), "good", _aiflowCmd, windows: true);
        var badBin = GhShim.Write(Path.Combine(_tmp, "bad.job"), "bad", _aiflowCmd, windows: true);

        // signed-in account + special characters (&, (, ), spaces)
        var ok = RunCmd("gh pr view --title \"a & (b)\"", goodBin, ghToken: null);
        Assert.True(ok.ExitCode == 0, $"stdout={ok.Stdout}\nstderr={ok.Stderr}");
        Assert.Contains("token=tok-good", ok.Stdout, StringComparison.Ordinal);
        Assert.Contains("a & (b)", ok.Stdout, StringComparison.Ordinal);

        // unsigned account -> exit 1 + error on stderr, real gh not run
        var fail = RunCmd("gh pr list", badBin, ghToken: null);
        Assert.Equal(1, fail.ExitCode);
        Assert.DoesNotContain("token=", fail.Stdout, StringComparison.Ordinal);
        Assert.Contains("bad", fail.Stderr, StringComparison.Ordinal);

        // explicit GH_TOKEN preserved even when gh_account is not signed in
        var explicitTok = RunCmd("gh pr list", badBin, ghToken: "bot-secret");
        Assert.True(explicitTok.ExitCode == 0, $"stdout={explicitTok.Stdout}\nstderr={explicitTok.Stderr}");
        Assert.Contains("token=bot-secret", explicitTok.Stdout, StringComparison.Ordinal);

        // exit code propagation
        var exit42 = RunCmd("gh exit42", goodBin, ghToken: null);
        Assert.Equal(42, exit42.ExitCode);
    }

    [SkippableFact]
    public void WindowsPowerShellRunsShimWithTokenSpecialCharsErrorAndExplicitToken()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only PowerShell test");
        var ps = ProcessRunner.Which("pwsh") ?? ProcessRunner.Which("powershell");
        Skip.If(ps is null, "PowerShell is needed");

        var goodBin = GhShim.Write(Path.Combine(_tmp, "ps-good.job"), "good", _aiflowCmd, windows: true);
        var badBin = GhShim.Write(Path.Combine(_tmp, "ps-bad.job"), "bad", _aiflowCmd, windows: true);

        var ok = RunShell(ps!, ["-NoProfile", "-NonInteractive", "-Command", "gh pr view --title 'a & (b)'"], goodBin, ghToken: null);
        Assert.Equal(0, ok.ExitCode);
        Assert.Contains("token=tok-good", ok.Stdout, StringComparison.Ordinal);
        Assert.Contains("a & (b)", ok.Stdout, StringComparison.Ordinal);

        var fail = RunShell(ps!, ["-NoProfile", "-NonInteractive", "-Command", "gh pr list"], badBin, ghToken: null);
        Assert.Equal(1, fail.ExitCode);
        Assert.DoesNotContain("token=", fail.Stdout, StringComparison.Ordinal);
        Assert.Contains("bad", fail.Stderr, StringComparison.Ordinal);

        var explicitTok = RunShell(ps!, ["-NoProfile", "-NonInteractive", "-Command", "gh pr list"], badBin, ghToken: "bot-secret");
        Assert.Equal(0, explicitTok.ExitCode);
        Assert.Contains("token=bot-secret", explicitTok.Stdout, StringComparison.Ordinal);
    }

    [SkippableFact]
    public void PosixShellRunsShimOnUnixAndWindowsGitBash()
    {
        var shell = OperatingSystem.IsWindows() ? FindGitBash() : ProcessRunner.Which("sh");
        Skip.If(shell is null, "POSIX shell is needed");

        var goodBin = GhShim.Write(Path.Combine(_tmp, "sh-good.job"), "good", _aiflowCmd);
        var badBin = GhShim.Write(Path.Combine(_tmp, "sh-bad.job"), "bad", _aiflowCmd);

        var goodPath = ToPosixPath(goodBin) + ":" + ToPosixPath(_realDir);
        var badPath = ToPosixPath(badBin) + ":" + ToPosixPath(_realDir);

        var ok = RunPosix(shell!, $"export PATH=\"{goodPath}:$PATH\"; gh pr view --title 'a & (b)'", ghToken: null);
        Assert.Equal(0, ok.ExitCode);
        Assert.Contains("token=tok-good", ok.Stdout, StringComparison.Ordinal);
        Assert.Contains("a & (b)", ok.Stdout, StringComparison.Ordinal);

        var fail = RunPosix(shell!, $"export PATH=\"{badPath}:$PATH\"; gh pr list", ghToken: null);
        Assert.Equal(1, fail.ExitCode);
        Assert.DoesNotContain("token=", fail.Stdout, StringComparison.Ordinal);
        Assert.Contains("bad", fail.Stderr, StringComparison.Ordinal);

        var explicitTok = RunPosix(shell!, $"export PATH=\"{badPath}:$PATH\"; gh pr list", ghToken: "bot-secret");
        Assert.Equal(0, explicitTok.ExitCode);
        Assert.Contains("token=bot-secret", explicitTok.Stdout, StringComparison.Ordinal);

        var exit42 = RunPosix(shell!, $"export PATH=\"{goodPath}:$PATH\"; gh exit42", ghToken: null);
        Assert.Equal(42, exit42.ExitCode);
    }

    private (int ExitCode, string Stdout, string Stderr) RunCmd(string command, string shimBin, string? ghToken)
    {
        var info = new ProcessStartInfo("cmd.exe")
        {
            Arguments = $"/d /s /c \"{command}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        var path = GhShim.PrependPath(GhShim.PrependPath(Environment.GetEnvironmentVariable("PATH"), _realDir), shimBin);
        info.Environment["PATH"] = path;
        if (ghToken is null)
        {
            info.Environment.Remove("GH_TOKEN");
        }
        else
        {
            info.Environment["GH_TOKEN"] = ghToken;
        }

        using var p = Process.Start(info)!;
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(TimeSpan.FromSeconds(30)), "cmd.exe timed out");
        Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(5));
        return (p.ExitCode, stdoutTask.Result, stderrTask.Result);
    }

    private static string? FindGitBash()
    {
        foreach (var candidate in new[]
        {
            @"C:\Program Files\Git\bin\bash.exe",
            @"C:\Program Files\Git\usr\bin\bash.exe",
            @"C:\Program Files (x86)\Git\bin\bash.exe",
        })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var found = ProcessRunner.Which("bash");
        if (found is not null
            && !found.Contains("System32", StringComparison.OrdinalIgnoreCase)
            && !found.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
        {
            return found;
        }

        return null;
    }

    private (int ExitCode, string Stdout, string Stderr) RunShell(string exe, IReadOnlyList<string> args, string shimBin, string? ghToken)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var a in args)
        {
            info.ArgumentList.Add(a);
        }

        var path = GhShim.PrependPath(GhShim.PrependPath(Environment.GetEnvironmentVariable("PATH"), _realDir), shimBin);
        info.Environment["PATH"] = path;
        if (ghToken is null)
        {
            info.Environment.Remove("GH_TOKEN");
        }
        else
        {
            info.Environment["GH_TOKEN"] = ghToken;
        }

        using var p = Process.Start(info)!;
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(TimeSpan.FromSeconds(30)), $"shell timed out: {exe}");
        Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(5));
        return (p.ExitCode, stdoutTask.Result, stderrTask.Result);
    }

    private (int ExitCode, string Stdout, string Stderr) RunPosix(string shell, string script, string? ghToken)
    {
        var info = new ProcessStartInfo(shell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
        if (ghToken is null)
        {
            info.Environment.Remove("GH_TOKEN");
        }
        else
        {
            info.Environment["GH_TOKEN"] = ghToken;
        }

        using var p = Process.Start(info)!;
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(TimeSpan.FromSeconds(30)), $"posix shell timed out: {shell}");
        Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(5));
        return (p.ExitCode, stdoutTask.Result, stderrTask.Result);
    }

    private static string ToPosixPath(string path)
    {
        var p = path.Replace('\\', '/');
        if (OperatingSystem.IsWindows() && p.Length > 1 && p[1] == ':')
        {
            p = "/" + char.ToLowerInvariant(p[0]) + p[2..];
        }

        return p;
    }

    private static void WriteFakeGh(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(dir, "gh.cmd");
            File.WriteAllText(cmd,
                "@echo off\r\n"
                + "if \"%~1\"==\"auth\" (\r\n"
                + "  if \"%~6\"==\"good\" (\r\n"
                + "    echo tok-good\r\n"
                + "    exit /b 0\r\n"
                + "  )\r\n"
                + "  exit /b 1\r\n"
                + ")\r\n"
                + "if \"%~1\"==\"exit42\" exit /b 42\r\n"
                + "echo token=%GH_TOKEN%\r\n"
                + "echo args=%*\r\n",
                new UTF8Encoding(false));
        }
        else
        {
            var sh = Path.Combine(dir, "gh");
            File.WriteAllText(sh,
                "#!/bin/sh\n"
                + "if [ \"$1\" = auth ]; then [ \"$6\" = good ] && echo tok-good && exit 0; exit 1; fi\n"
                + "if [ \"$1\" = exit42 ]; then exit 42; fi\n"
                + "echo \"token=$GH_TOKEN\"\n"
                + "echo \"args=$*\"\n",
                new UTF8Encoding(false));
            File.SetUnixFileMode(sh,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }
}
