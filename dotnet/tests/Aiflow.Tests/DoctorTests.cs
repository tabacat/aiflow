using System.Text.Json.Nodes;
using Aiflow.Commands;
using Aiflow.Core;
using Aiflow.Testing;

namespace Aiflow.Tests;

/// <summary><c>aiflow doctor</c>: the checks, <c>--quick</c>, <c>--hook</c>, the engine line, outside a repository.</summary>
public sealed class DoctorTests : CliCase
{
    public DoctorTests()
    {
        foreach (var tool in (string[])["git", "gh", "claude"])
        {
            Tools[tool] = "/usr/bin/" + tool;
        }

        // opencode from the aiflow home, not from this machine
        Directory.CreateDirectory(Env.AiflowHome);
        AiflowJson.Write(Path.Combine(Env.AiflowHome, "config.json"), new JsonObject { ["opencode"] = "oc" });
        Tools["oc"] = "/opt/oc";
        // no ~/.config/ai-review/token in this home
        Variables["HOME"] = Tmp;
        Variables["USERPROFILE"] = Tmp;
        SetConfig(new() { ["reviewer_model"] = "deepseek/deepseek-chat" });
        OnGitHub = [.. DoctorCommand.LabelNames(Store)];
        BaseBranch = JsonRead.Str(Store.Config()["base_branch"]);
        GhAccount.ForgetTokens();
        Runner.Answer = Answer;
    }

    private List<string> OnGitHub { get; set; } = [];

    private string BaseBranch { get; }

    private bool LsRemoteFinds { get; set; } = true;

    private const string Min = "2.1.354";

    private string ClaudeVersion { get; set; } = Min + " (Claude Code)\n";

    [Fact]
    public void EverythingInPlacePasses()
    {
        SetConfig(new() { ["reviewer_tool"] = "opencode", ["reviewer_model"] = "deepseek/deepseek-chat" });
        var (code, stdout, stderr) = Run("doctor");
        Assert.Equal(string.Empty, stderr);
        var lines = Lines(stdout);
        Assert.Equal($"✓ движок: dotnet — {CommandLine![^1]} (aiflow {BuildInfo.Current})", lines[0]);
        Assert.Contains("✓ git", lines);
        Assert.Contains("✓ gh", lines);
        Assert.Contains("✓ claude (cli-claude 1.0.0)", lines);
        Assert.Contains("✓ opencode (cli-opencode 1.0.0)", lines);
        Assert.Contains("✓ .aiflow/config.json", lines);
        Assert.Contains("✓ review_identity: self", lines);
        Assert.Contains("✓ reviewer_tool: opencode", lines);
        Assert.Contains("✓ gh авторизован", lines);
        Assert.Contains("✓ метки GitHub: " + string.Join(", ", OnGitHub), lines);
        Assert.Contains($"✓ ветка {BaseBranch} на origin", lines);
        Assert.DoesNotContain(lines, l => l.Contains("python", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, code);
    }

    [Fact]
    public void PluginDetectErrorFailsFullDoctorButNotQuick()
    {
        var detectCalls = 0;
        Aiflow.Core.CliTools.CliBridge.Current = new TestCliPlugins.FakeBridge((pluginId, method, _) =>
        {
            if (method == "cli.detect")
            {
                detectCalls++;
                if (pluginId == "cli-claude")
                {
                    return new JsonObject { ["installed"] = true, ["signed_in"] = true, ["error"] = "Claude Code 2.1.3 is too old; claude update" };
                }
            }

            return new JsonObject { ["installed"] = true, ["signed_in"] = true };
        });

        // --quick skips cli.detect
        var (quickCode, _, _) = Run("doctor", "--quick");
        Assert.Equal(0, quickCode);
        Assert.Equal(0, detectCalls);

        // full doctor calls cli.detect and surfaces the plugin error
        var (code, stdout, _) = Run("doctor");
        Assert.Equal(1, code);
        Assert.True(detectCalls > 0);
        Assert.Contains(Lines(stdout), l => l.Contains("2.1.3", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingLabelsAndBranchFail()
    {
        OnGitHub = [OnGitHub[0]];
        LsRemoteFinds = false;
        var (code, stdout, _) = Run("doctor");
        Assert.Equal(1, code);
        var all = DoctorCommand.LabelNames(Store);
        Assert.Contains("✗ метки GitHub: " + string.Join(", ", all) + " — нет в репозитории: " + string.Join(", ", all.Skip(1))
            + " — aiflow init создаст их", Lines(stdout));
        Assert.Contains($"✗ ветка {BaseBranch} на origin — git push origin {BaseBranch} или поправьте base_branch в .aiflow/config.json", Lines(stdout));
    }

    [Fact]
    public void TheBaseBranchIsLookedUpAsAFullRef()
    {
        Run("doctor");
        Assert.Contains(Runner.Args, a => a.SequenceEqual(["ls-remote", "--heads", "origin", $"refs/heads/{BaseBranch}"]));
    }

    [Fact]
    public void UnreadableLabelsSayWhy()
    {
        Runner.Answer = call => call.Cmd is ["gh", "label", ..]
            ? RecordingRunner.Result(call, 1, stderr: "HTTP 401: Bad credentials\n")
            : Answer(call);
        var lines = Lines(Run("doctor").Out);
        Assert.Contains("✗ метки GitHub: " + string.Join(", ", OnGitHub) + " — список меток не прочитан: HTTP 401: Bad credentials", lines);
    }

    [Fact]
    public void QuickRunsNoProcess()
    {
        var (code, stdout, _) = Run("doctor", "--quick");
        Assert.Equal(0, code);
        Assert.Empty(Runner.Calls);
        Assert.Contains(Lines(stdout), l => l.StartsWith("✓ reviewer_tool:", StringComparison.Ordinal));
    }

    [Fact]
    public void OpencodeReviewerWithoutAModelRunsItsDefaultAndPasses()
    {
        SetConfig(new() { ["reviewer_tool"] = "opencode", ["reviewer_model"] = string.Empty });
        var (code, stdout, _) = Run("doctor", "--quick");
        Assert.Equal(0, code);
        Assert.Equal("✓ reviewer_tool: opencode", Lines(stdout)[^1]);
        Assert.Equal((0, string.Empty, string.Empty), Run("doctor", "--hook"));
    }

    [Fact]
    public void ReviewerOnAnotherCliIsLookedUpAndNeedsNoModel()
    {
        SetConfig(new() { ["reviewer_tool"] = "codex", ["reviewer_model"] = string.Empty });
        var (code, stdout, _) = Run("doctor", "--quick");
        Assert.Equal(0, code);
        var lines = Lines(stdout);
        Assert.Equal("✓ reviewer_tool: codex", lines[^1]);
        Assert.DoesNotContain(lines, l => l.Contains("reviewer_model", StringComparison.Ordinal));
        Assert.Empty(Runner.Calls); // a lookup, no process

        SetConfig(new() { ["reviewer_tool"] = "custom-nope" });
        Assert.Contains(Lines(Run("doctor", "--quick").Out), l => l.StartsWith("✗ reviewer_tool: custom-nope", StringComparison.Ordinal));
    }

    [Fact]
    public void EngineLineWithoutTheCommandLineAndInEnglish()
    {
        CommandLine = null;
        Assert.Equal($"✓ движок: dotnet — ? (aiflow {BuildInfo.Current})", Lines(Run("doctor", "--quick").Out)[0]);
        CommandLine = ["dotnet", "/opt/aiflow/aiflow.dll"];
        SetLang("en");
        Assert.Equal($"✓ engine: dotnet — /opt/aiflow/aiflow.dll (aiflow {BuildInfo.Current})", Lines(Run("doctor", "--quick").Out)[0]);
    }

    [Fact]
    public void OutsideARepository()
    {
        RepoRoot = () => throw new AiflowError("not a git repository");
        Aiflow.Core.CliTools.CliRegistry.Current = Aiflow.Core.CliTools.CliRegistry.Empty;
        var (code, stdout, stderr) = Run("doctor");
        Assert.Equal(1, code);
        Assert.Equal(string.Empty, stderr);
        var lines = Lines(stdout);
        Assert.Contains(lines, l => l.StartsWith("✗ default_tool", StringComparison.Ordinal));
        Assert.Equal("✗ git-репозиторий — запустите в репозитории", lines[^1]);
    }

    [Fact]
    public void BotIdentityNeedsAToken()
    {
        SetConfig(new() { ["review_identity"] = "bot" });
        Assert.Contains("✗ токен бота — REVIEW_BOT_TOKEN или ~/.config/ai-review/token", Lines(Run("doctor", "--quick").Out));
        Variables["REVIEW_BOT_TOKEN"] = "x";
        Assert.Contains("✓ токен бота", Lines(Run("doctor", "--quick").Out));
        Variables.Remove("REVIEW_BOT_TOKEN");
        Directory.CreateDirectory(Path.Combine(Tmp, ".config", "ai-review"));
        File.WriteAllText(Path.Combine(Tmp, ".config", "ai-review", "token"), "t");
        Assert.Contains("✓ токен бота", Lines(Run("doctor", "--quick").Out));
        SetConfig(new() { ["review_identity"] = "robot" });
        Assert.Contains("✗ review_identity: robot — ожидается self или bot", Lines(Run("doctor", "--quick").Out));
    }

    [Fact]
    public void GhAccountIsSignedInOnlyInTheFullRun()
    {
        SetConfig(new() { ["gh_account"] = "anon-cat" });
        Assert.Contains("✓ gh_account: anon-cat", Lines(Run("doctor", "--quick").Out));
        Assert.Contains("✗ gh_account: anon-cat — gh auth login под anon-cat, затем gh auth switch обратно на прежний аккаунт",
            Lines(Run("doctor").Out));
        SetConfig(new() { ["gh_account"] = "bad login" });
        Assert.Contains("✗ gh_account: bad login — gh auth login под bad login, затем gh auth switch обратно на прежний аккаунт",
            Lines(Run("doctor", "--quick").Out));
    }

    [Fact]
    public void HookPrintsTheFailedQuickChecksAsOneJsonLine()
    {
        Aiflow.Core.CliTools.CliRegistry.Current = Aiflow.Core.CliTools.CliRegistry.Empty;
        SetConfig(new() { ["review_identity"] = "robot" });
        var (code, stdout, stderr) = Run("doctor", "--hook");
        Assert.Equal((0, string.Empty), (code, stderr));
        var msg = JsonRead.Str(AiflowJson.Parse(stdout)!["systemMessage"]);
        Assert.Contains("aiflow: среда не готова", msg, StringComparison.Ordinal);
        Assert.Contains("✗ default_tool", msg, StringComparison.Ordinal);
        Assert.Contains("✗ review_identity: robot — ожидается self или bot", msg, StringComparison.Ordinal);
        Assert.Empty(Runner.Calls); // quick: no process
    }

    [Fact]
    public void HookIsSilentWhenAllIsWellOrTheProjectIsNotSetUp()
    {
        Assert.Equal((0, string.Empty, string.Empty), Run("doctor", "--hook"));
        Tools.Remove("claude");
        File.Delete(Path.Combine(Root, ".aiflow", "config.json"));
        Assert.Equal((0, string.Empty, string.Empty), Run("doctor", "--hook"));
        RepoRoot = () => throw new AiflowError("not a git repository");
        Assert.Equal((0, string.Empty, string.Empty), Run("doctor", "--hook"));
    }

    [Fact]
    public void NotSetUpProjectSaysRunInit()
    {
        File.Delete(Path.Combine(Root, ".aiflow", "config.json"));
        var (code, stdout, _) = Run("doctor");
        Assert.Equal(1, code);
        var lines = Lines(stdout);
        Assert.Contains("✗ .aiflow/config.json — выполните aiflow init", lines);
        Assert.DoesNotContain(lines, l => l.Contains("reviewer_model", StringComparison.Ordinal) || l.Contains("метки", StringComparison.Ordinal));
    }

    private static List<string> Lines(string stdout) => [.. stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)];

    private ProcessResult Answer(RecordedCall call) => call.Cmd switch
    {
        ["gh", "label", "list", ..] => RecordingRunner.Result(call, 0,
            AiflowJson.Dumps(new JsonArray([.. OnGitHub.Select(n => (JsonNode)new JsonObject { ["name"] = n })]))),
        ["claude", "--version"] => RecordingRunner.Result(call, 0, ClaudeVersion),
        ["git", "ls-remote", ..] => RecordingRunner.Result(call, 0, LsRemoteFinds ? $"abc\trefs/heads/{BaseBranch}\n" : string.Empty),
        [_, "auth", "token", ..] => RecordingRunner.Result(call, 1, stderr: "no account\n"),
        _ => RecordingRunner.Result(call),
    };
}
