using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Tools.Sessions;

namespace Aiflow.Tools.Tests;

[Collection(ProcessStateCollection.Name)]
public sealed class GitCoAuthorHooksTests : IDisposable
{
    private readonly TempEnv _env = new();

    public void Dispose() => _env.Dispose();

    private static string Forward(string path) => path.Replace('\\', '/');

    [Theory]
    [InlineData(CliCatalog.Antigravity, "gemini-4-neon", "Gemini (gemini-4-neon) <200291788+gemini-code-assist@users.noreply.github.com>")]
    [InlineData(CliCatalog.Codex, "gpt-5.4", "Codex (gpt-5.4) <267193182+codex@users.noreply.github.com>")]
    [InlineData(CliCatalog.Cursor, "composer-1", "Cursor (composer-1) <cursoragent@cursor.com>")]
    [InlineData(CliCatalog.Opencode, "opencode-go/deepseek", "opencode (opencode-go/deepseek) <219766164+opencode-agent[bot]@users.noreply.github.com>")]
    [InlineData(CliCatalog.Qwen, "qwen3-coder", "Qwen Code (qwen3-coder) <214976079+qwen-coder[bot]@users.noreply.github.com>")]
    public void TurnEnv_sets_coauthor_and_git_config_for_non_claude_clis(string tool, string model, string expectedCoAuthor)
    {
        var home = Path.Combine(_env.Dir, "home");
        var seams = new HostedSeams { Home = home, Aiflow = () => ["/bin/dotnet", "/app/Aiflow.dll"] };
        HostedCli cli = tool switch
        {
            CliCatalog.Antigravity => new AntigravityCli(_env.Dir, seams),
            CliCatalog.Codex => new CodexCli(_env.Dir, seams),
            CliCatalog.Cursor => new CursorCli(_env.Dir, seams),
            CliCatalog.Opencode => new OpencodeCli(_env.Dir, seams),
            CliCatalog.Qwen => new QwenCli(_env.Dir, seams),
            _ => throw new ArgumentOutOfRangeException(nameof(tool)),
        };

        var env = cli.TurnEnv(new JsonObject { ["sid"] = $"{tool}-1", ["model"] = model });

        Assert.Equal(expectedCoAuthor, JsonRead.AsString(env[CoAuthor.EnvVariable]));
        Assert.Equal("/bin/dotnet", JsonRead.AsString(env["AIFLOW_HOOK_BIN"]));
        Assert.Equal("/app/Aiflow.dll", JsonRead.AsString(env["AIFLOW_HOOK_DLL"]));
        Assert.Equal("0", JsonRead.AsString(env["AIFLOW_ORIG_GIT_CONFIG_COUNT"]));
        Assert.Equal("1", JsonRead.AsString(env["GIT_CONFIG_COUNT"]));
        Assert.Equal("core.hooksPath", JsonRead.AsString(env["GIT_CONFIG_KEY_0"]));
        Assert.Equal(Forward(GitCoAuthorHooks.HooksDir(home)), JsonRead.AsString(env["GIT_CONFIG_VALUE_0"]));
        // TurnEnv stays pure: no hook files written on disk yet
        Assert.False(Directory.Exists(GitCoAuthorHooks.HooksDir(home)));
    }

    [Fact]
    public void TurnEnv_skips_git_config_when_aiflow_exe_is_unavailable()
    {
        var home = Path.Combine(_env.Dir, "home");
        var cli = new CodexCli(_env.Dir, new HostedSeams { Home = home, Aiflow = () => null });

        var env = cli.TurnEnv(new JsonObject { ["sid"] = "codex-1", ["model"] = "gpt-5.4" });

        Assert.False(env.ContainsKey(CoAuthor.EnvVariable));
        Assert.False(env.ContainsKey("GIT_CONFIG_COUNT"));
    }

    [Fact]
    public void ApplyEnv_preserves_existing_git_config_count()
    {
        var home = Path.Combine(_env.Dir, "home");
        var env = new JsonObject();
        GitCoAuthorHooks.ApplyEnv(env, CliCatalog.Codex, "gpt-5.4", home, ["/bin/aiflow"],
            name => name == "GIT_CONFIG_COUNT" ? "2" : null);

        Assert.Equal("2", JsonRead.AsString(env["AIFLOW_ORIG_GIT_CONFIG_COUNT"]));
        Assert.Equal("3", JsonRead.AsString(env["GIT_CONFIG_COUNT"]));
        Assert.Equal("core.hooksPath", JsonRead.AsString(env["GIT_CONFIG_KEY_2"]));
        Assert.Equal(Forward(GitCoAuthorHooks.HooksDir(home)), JsonRead.AsString(env["GIT_CONFIG_VALUE_2"]));
        Assert.Equal(string.Empty, JsonRead.AsString(env["AIFLOW_HOOK_DLL"]));
    }

    [Fact]
    public void Claude_holder_clears_aiflow_coauthor_in_launch_and_reviewer_env()
    {
        var fake = new FakeAgentCli(CliCatalog.Claude, _env.Dir, home: Path.Combine(_env.Dir, "home"));
        _env.Trust(_env.Dir);
        var (sid, output) = fake.Cli.Launch(new LaunchSpec { Agent = "aiflow:worker", Name = "worker: a", Prompt = "do it" });
        Assert.True(sid is not null, output);
        var launchEnv = (JsonObject)Assert.Single(fake.Turns)["launch"]!["env"]!;
        Assert.Equal(string.Empty, JsonRead.AsString(launchEnv[CoAuthor.EnvVariable]));

        var spec = new ReviewerSpec("claude-0000abcd", "reviewer", "Only read.\n", [], "sonnet", "high",
            new Dictionary<string, string>(), _env.Dir);
        var reviewerEnv = (JsonObject)((HolderCli)fake.Cli).ReviewerLaunch(spec)!["env"]!;
        Assert.Equal(string.Empty, JsonRead.AsString(reviewerEnv[CoAuthor.EnvVariable]));
    }

    [Fact]
    public void Ensure_writes_lf_client_hooks_without_fsmonitor_watchman()
    {
        var home = Path.Combine(_env.Dir, "home");
        var dir = GitCoAuthorHooks.Ensure(home);

        Assert.False(File.Exists(Path.Combine(dir, "fsmonitor-watchman")));
        Assert.False(File.Exists(Path.Combine(dir, "pre-receive")));
        foreach (var hook in GitCoAuthorHooks.ClientHooks)
        {
            var path = Path.Combine(dir, hook);
            Assert.True(File.Exists(path), $"missing hook {hook}");
            var text = File.ReadAllText(path, new UTF8Encoding(false));
            Assert.StartsWith("#!/bin/sh\n", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\r", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Real_git_commit_adds_coauthor_dedups_amend_skips_merge_and_forwards_repo_hooks()
    {
        var home = Path.Combine(_env.Dir, "home");
        var repo = Directory.CreateDirectory(Path.Combine(_env.Dir, "repo")).FullName;
        var hooksDir = GitCoAuthorHooks.Ensure(home);

        // Minimal sh fake of `aiflow git-hook prepare-commit-msg` to verify the full git + sh hook pipeline
        var fakeAiflow = Path.Combine(_env.Dir, "fake-aiflow.sh");
        WriteExecutable(fakeAiflow, string.Join("\n",
            "#!/bin/sh",
            "if [ \"$1\" = \"git-hook\" ] && [ \"$2\" = \"prepare-commit-msg\" ]; then",
            "  msg=\"$3\"",
            "  src=\"$4\"",
            "  if [ \"$src\" = \"merge\" ] || [ \"${AIFLOW_SKIP_COAUTHOR:-}\" = \"1\" ]; then exit 0; fi",
            "  if grep -Fqi \"Co-Authored-By: ${AIFLOW_COAUTHOR}\" \"$msg\"; then exit 0; fi",
            "  printf '\\nCo-Authored-By: %s\\n' \"$AIFLOW_COAUTHOR\" >> \"$msg\"",
            "fi",
            "exit 0") + "\n");

        var coAuthor = CoAuthor.Format(CliCatalog.Antigravity, "gemini-4-neon")!;
        var sessionEnv = GhAccount.CurrentEnvironment();
        var envObj = new JsonObject();
        GitCoAuthorHooks.ApplyEnv(envObj, CliCatalog.Antigravity, "gemini-4-neon", home, [fakeAiflow], _ => null);
        foreach (var (k, v) in envObj)
        {
            sessionEnv[k] = JsonRead.Str(v);
        }

        static ProcessResult Git(string dir, IReadOnlyDictionary<string, string>? env, params string[] args) =>
            ProcessRunner.Run(["git", "-C", dir, "-c", "user.name=Test User", "-c", "user.email=test@example.com", .. args], dir, 60, env);

        Assert.Equal(0, Git(repo, null, "init", "-q", "-b", "main").ExitCode);
        var configBefore = File.ReadAllText(Path.Combine(repo, ".git", "config"));

        // 1. Plain commit gets Co-Authored-By without modifying .git/config or tracked files
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\n");
        Assert.Equal(0, Git(repo, sessionEnv, "add", "a.txt").ExitCode);
        Assert.Equal(0, Git(repo, sessionEnv, "commit", "-q", "-m", "Initial change").ExitCode);

        var body1 = Git(repo, null, "log", "-1", "--format=%B").Stdout;
        Assert.Contains($"Co-Authored-By: {coAuthor}", body1, StringComparison.Ordinal);
        Assert.Equal(configBefore, File.ReadAllText(Path.Combine(repo, ".git", "config")));
        Assert.Equal("a.txt", Git(repo, null, "ls-files").Stdout.Trim());

        // 2. --amend does not duplicate Co-Authored-By
        Assert.Equal(0, Git(repo, sessionEnv, "commit", "-q", "--amend", "--no-edit").ExitCode);
        var body2 = Git(repo, null, "log", "-1", "--format=%B").Stdout;
        Assert.Equal(1, body2.Split($"Co-Authored-By: {coAuthor}", StringSplitOptions.None).Length - 1);

        // 3. Merge commit skips Co-Authored-By
        Assert.Equal(0, Git(repo, null, "checkout", "-q", "-b", "side").ExitCode);
        File.WriteAllText(Path.Combine(repo, "side.txt"), "side\n");
        Assert.Equal(0, Git(repo, null, "add", "side.txt").ExitCode);
        Assert.Equal(0, Git(repo, null, "commit", "-q", "-m", "Side commit").ExitCode);
        Assert.Equal(0, Git(repo, null, "checkout", "-q", "main").ExitCode);
        File.WriteAllText(Path.Combine(repo, "main.txt"), "main\n");
        Assert.Equal(0, Git(repo, null, "add", "main.txt").ExitCode);
        Assert.Equal(0, Git(repo, null, "commit", "-q", "-m", "Main commit").ExitCode);
        Assert.Equal(0, Git(repo, sessionEnv, "merge", "-q", "--no-ff", "-m", "Merge side", "side").ExitCode);
        var mergeBody = Git(repo, null, "log", "-1", "--format=%B").Stdout;
        Assert.DoesNotContain("Co-Authored-By:", mergeBody, StringComparison.Ordinal);

        // 4. Existing .git/hooks/pre-commit runs and failure propagates
        var marker = Path.Combine(_env.Dir, "pre-commit-ran.txt");
        WriteExecutable(Path.Combine(repo, ".git", "hooks", "pre-commit"),
            $"#!/bin/sh\necho ran > \"{Forward(marker)}\"\nexit 1\n");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "two\n");
        Assert.Equal(0, Git(repo, sessionEnv, "add", "b.txt").ExitCode);
        var failed = Git(repo, sessionEnv, "commit", "-q", "-m", "Blocked by pre-commit");
        Assert.NotEqual(0, failed.ExitCode);
        Assert.True(File.Exists(marker));
        File.Delete(Path.Combine(repo, ".git", "hooks", "pre-commit"));

        // 5. Custom core.hooksPath forwarding, including stdin-consuming post-rewrite hook
        var customHooks = Directory.CreateDirectory(Path.Combine(_env.Dir, "custom-hooks")).FullName;
        var stdinCapture = Path.Combine(_env.Dir, "stdin-capture.txt");
        WriteExecutable(Path.Combine(customHooks, "post-rewrite"),
            $"#!/bin/sh\ncat > \"{Forward(stdinCapture)}\"\nexit 0\n");
        Assert.Equal(0, Git(repo, null, "config", "core.hooksPath", Forward(customHooks)).ExitCode);
        Assert.Equal(0, Git(repo, sessionEnv, "commit", "-q", "-m", "With custom hooks").ExitCode);
        Assert.Equal(0, Git(repo, sessionEnv, "commit", "-q", "--amend", "--no-edit").ExitCode);
        Assert.True(File.Exists(stdinCapture));
        Assert.False(string.IsNullOrWhiteSpace(File.ReadAllText(stdinCapture)));
        Assert.NotEqual(Forward(customHooks), Forward(hooksDir));
    }

    private static void WriteExecutable(string path, string content)
    {
        File.WriteAllText(path, content, new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }
}
