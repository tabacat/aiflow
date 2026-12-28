using System.Text;
using System.Text.Json.Nodes;

namespace Aiflow.Core.Tests;

public sealed class GhShimTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), $"aiflow-ghshim-{Guid.NewGuid():N}");

    public GhShimTests() => Directory.CreateDirectory(_tmp);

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

    [Fact]
    public void WriteGeneratesPosixAndWindowsShimsWithoutPs1()
    {
        var job = Path.Combine(_tmp, "s1.job");
        var bin = GhShim.Write(job, "tabacat", ["C:\\Program Files\\aiflow\\aiflow.exe"], windows: true);

        Assert.Equal(Path.Combine(job, "bin"), bin);
        var sh = Path.Combine(bin, "gh");
        var cmd = Path.Combine(bin, "gh.cmd");
        var ps1 = Path.Combine(bin, "gh.ps1");
        Assert.True(File.Exists(sh));
        Assert.True(File.Exists(cmd));
        Assert.False(File.Exists(ps1));

        var shText = File.ReadAllText(sh, Encoding.UTF8);
        Assert.StartsWith("#!/bin/sh\n# aiflow-gh-shim\n", shText, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\n", shText, StringComparison.Ordinal);
        Assert.Contains("'gh-shim' '--user' 'tabacat' '--shim-dir'", shText, StringComparison.Ordinal);
        Assert.EndsWith(" -- \"$@\"\n", shText, StringComparison.Ordinal);

        var cmdText = File.ReadAllText(cmd, Encoding.UTF8);
        Assert.StartsWith("@echo off\r\nrem aiflow-gh-shim\r\n", cmdText, StringComparison.Ordinal);
        Assert.Contains("\"C:\\Program Files\\aiflow\\aiflow.exe\" \"gh-shim\" \"--user\" \"tabacat\" \"--shim-dir\"", cmdText, StringComparison.Ordinal);
        Assert.EndsWith(" -- %*\r\nexit /b %ERRORLEVEL%\r\n", cmdText, StringComparison.Ordinal);

        Assert.True(GhShim.IsShim(sh));
        Assert.True(GhShim.IsShim(cmd));
    }

    [Fact]
    public void WriteEscapesSpecialCharactersInPaths()
    {
        var job = Path.Combine(_tmp, "100% 'job'");
        var bin = GhShim.Write(job, "tabacat", ["/opt/it's/aiflow"], windows: true);

        var shText = File.ReadAllText(Path.Combine(bin, "gh"), Encoding.UTF8);
        Assert.Contains("'/opt/it'\\''s/aiflow'", shText, StringComparison.Ordinal);

        var cmdText = File.ReadAllText(Path.Combine(bin, "gh.cmd"), Encoding.UTF8);
        Assert.Contains("100%%", cmdText, StringComparison.Ordinal);
    }

    [Fact]
    public void PrepareCreatesAndCleansUpShimsBasedOnConfig()
    {
        var repo = Path.Combine(_tmp, "repo");
        var job = Path.Combine(_tmp, "s2.job");
        Directory.CreateDirectory(Path.Combine(repo, ".aiflow"));
        AiflowJson.Write(Path.Combine(repo, ".aiflow", "config.json"), new JsonObject { ["gh_account"] = "tabacat" });

        var bin = GhShim.Prepare(job, repo, ["aiflow"]);
        Assert.NotNull(bin);
        Assert.True(File.Exists(Path.Combine(bin!, "gh")));

        // removing gh_account cleans up stale shims
        AiflowJson.Write(Path.Combine(repo, ".aiflow", "config.json"), new JsonObject());
        Assert.Null(GhShim.Prepare(job, repo, ["aiflow"]));
        Assert.False(File.Exists(Path.Combine(bin!, "gh")));
        Assert.False(File.Exists(Path.Combine(bin!, "gh.cmd")));
    }

    [Fact]
    public void PrependPathDeduplicatesCaseInsensitivelyOnWindows()
    {
        var win = GhShim.PrependPath(@"C:\Windows;c:/job/bin/;C:\Tools", @"C:\job\bin", separator: ';', windows: true);
        Assert.Equal(@"C:\job\bin;C:\Windows;C:\Tools", win);

        var unix = GhShim.PrependPath("/usr/bin:/job/bin:/bin", "/job/bin", separator: ':', windows: false);
        Assert.Equal("/job/bin:/usr/bin:/bin", unix);
    }

    [Fact]
    public void IsShimSkipsLargeBinariesAndNonShims()
    {
        var big = Path.Combine(_tmp, "gh.exe");
        File.WriteAllText(big, new string('x', 8192) + GhShim.Marker);
        Assert.False(GhShim.IsShim(big));

        var small = Path.Combine(_tmp, "plain");
        File.WriteAllText(small, "#!/bin/sh\necho hi\n");
        Assert.False(GhShim.IsShim(small));
    }

    [Fact]
    public void FindRealGhAndFindOnPathSkipShims()
    {
        var shimDir1 = Path.Combine(_tmp, "job1");
        var shimDir2 = Path.Combine(_tmp, "job2");
        var bin1 = GhShim.Write(shimDir1, "tabacat", ["aiflow"]);
        var bin2 = GhShim.Write(shimDir2, "other", ["aiflow"]);

        var realDir = Path.Combine(_tmp, "real");
        Directory.CreateDirectory(realDir);
        var realGh = Path.Combine(realDir, OperatingSystem.IsWindows() ? "gh.cmd" : "gh");
        File.WriteAllText(realGh, OperatingSystem.IsWindows() ? "@echo off\r\necho real\r\n" : "#!/bin/sh\necho real\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(realGh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var path = string.Join(Path.PathSeparator, bin1, bin2, realDir);
        Assert.Equal(realGh, GhShim.FindRealGh(path, bin1, includeRegistryFallback: false), ignoreCase: OperatingSystem.IsWindows());
        Assert.Equal(realGh, ProcessRunner.FindOnPath("gh", path), ignoreCase: OperatingSystem.IsWindows());
    }

    [Theory]
    [InlineData(new[] { "auth", "login" }, true)]
    [InlineData(new[] { "auth", "logout" }, true)]
    [InlineData(new[] { "auth", "switch" }, true)]
    [InlineData(new[] { "auth", "refresh" }, true)]
    [InlineData(new[] { "auth", "token", "--user", "tabacat" }, true)]
    [InlineData(new[] { "auth", "token", "--user=tabacat" }, true)]
    [InlineData(new[] { "auth", "token", "-u", "tabacat" }, true)]
    [InlineData(new[] { "auth", "token", "-utabacat" }, true)]
    [InlineData(new[] { "auth", "status" }, false)]
    [InlineData(new[] { "auth", "token" }, false)]
    [InlineData(new[] { "auth", "git-credential" }, false)]
    [InlineData(new[] { "pr", "view", "1" }, false)]
    public void ShouldPassThroughMatchesExpectedAuthSubcommands(string[] ghArgs, bool expected) =>
        Assert.Equal(expected, GhShim.ShouldPassThrough(ghArgs));

    [Fact]
    public void RunInjectsTokenRemovesShimDirAndPropagatesExitCode()
    {
        var stderr = new StringWriter();
        string? capturedExe = null;
        IReadOnlyList<string>? capturedArgs = null;
        IReadOnlyDictionary<string, string>? capturedEnv = null;

        var code = GhShim.Run(
            ["--user", "tabacat", "--shim-dir", "/tmp/job/bin", "--", "pr", "view", "42"],
            stderr,
            getEnv: name => name == "PATH" ? "/tmp/job/bin" + Path.PathSeparator + "/usr/bin" : null,
            findRealGh: (_, _) => "/usr/bin/gh",
            fetchToken: (exe, login, env) =>
            {
                Assert.Equal("/usr/bin/gh", exe);
                Assert.Equal("tabacat", login);
                Assert.False(env.ContainsKey("GH_TOKEN"));
                return (0, "gho_secret_token\n");
            },
            execGh: (exe, args, env) =>
            {
                capturedExe = exe;
                capturedArgs = args;
                capturedEnv = env;
                return 7;
            });

        Assert.Equal(7, code);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Equal("/usr/bin/gh", capturedExe);
        Assert.Equal(["pr", "view", "42"], capturedArgs);
        Assert.Equal("gho_secret_token", capturedEnv!["GH_TOKEN"]);
        var pathKey = capturedEnv.Keys.First(k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("/tmp/job/bin", capturedEnv[pathKey], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RunFailsWithLocalizedErrorWhenAccountIsNotSignedIn()
    {
        var stderr = new StringWriter();
        var ran = false;

        var code = GhShim.Run(
            ["--user", "tabacat", "--", "pr", "list"],
            stderr,
            getEnv: _ => null,
            findRealGh: (_, _) => "/usr/bin/gh",
            fetchToken: (_, _, _) => (1, string.Empty),
            execGh: (_, _, _) =>
            {
                ran = true;
                return 0;
            });

        Assert.Equal(1, code);
        Assert.False(ran);
        Assert.Equal(GhAccount.NotSignedInError("tabacat") + "\n", stderr.ToString());
    }

    [Fact]
    public void RunPreservesExplicitGhTokenWithoutFetching()
    {
        var stderr = new StringWriter();
        var fetched = false;
        string? seenToken = null;

        var code = GhShim.Run(
            ["--user", "tabacat", "--", "pr", "list"],
            stderr,
            getEnv: name => name == "GH_TOKEN" ? "bot-token" : null,
            findRealGh: (_, _) => "/usr/bin/gh",
            fetchToken: (_, _, _) =>
            {
                fetched = true;
                return (1, string.Empty);
            },
            execGh: (_, _, env) =>
            {
                seenToken = env["GH_TOKEN"];
                return 0;
            });

        Assert.Equal(0, code);
        Assert.False(fetched);
        Assert.Equal("bot-token", seenToken);
    }

    [Fact]
    public void RunPassesAuthCommandsThroughWithoutFetchingToken()
    {
        var stderr = new StringWriter();
        var fetched = false;
        IReadOnlyList<string>? seenArgs = null;

        var code = GhShim.Run(
            ["--user", "tabacat", "--", "auth", "token", "--user", "other"],
            stderr,
            getEnv: _ => null,
            findRealGh: (_, _) => "/usr/bin/gh",
            fetchToken: (_, _, _) =>
            {
                fetched = true;
                return (0, "tok");
            },
            execGh: (_, args, _) =>
            {
                seenArgs = args;
                return 0;
            });

        Assert.Equal(0, code);
        Assert.False(fetched);
        Assert.Equal(["auth", "token", "--user", "other"], seenArgs);
    }

    [Fact]
    public void RunFailsWhenRealGhIsMissing()
    {
        var stderr = new StringWriter();
        var code = GhShim.Run(
            ["--user", "tabacat", "--", "pr", "list"],
            stderr,
            getEnv: _ => null,
            findRealGh: (_, _) => null);

        Assert.Equal(1, code);
        Assert.Contains("'gh'", stderr.ToString(), StringComparison.Ordinal);
    }
}
