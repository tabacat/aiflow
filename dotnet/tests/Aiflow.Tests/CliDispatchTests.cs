using Aiflow.Core;

namespace Aiflow.Tests;

/// <summary>What <see cref="Cli"/> does around the commands: the repository, the errors, the carve-outs.</summary>
public sealed class CliDispatchTests() : CliCase("en")
{
    [Fact]
    public void CommandOutsideARepositoryIsRefused()
    {
        RepoRoot = () => throw new AiflowError("not a git repository");
        var (code, stdout, stderr) = Run("status");
        Assert.Equal(1, code);
        Assert.Equal(string.Empty, stdout);
        Assert.Equal("takt: run takt inside a git repository\n", stderr);
        SetLang("ru");
        Assert.Equal("takt: запустите takt внутри git-репозитория\n", Run("tick").Err);
    }

    [Fact]
    public void RootlessCommandDoesNotNeedARepository()
    {
        RepoRoot = () => throw new AiflowError("not a git repository");
        var (code, stdout, stderr) = Run("node", "status", "--json");
        Assert.Equal(0, code);
        Assert.Equal(string.Empty, stderr);
        Assert.Contains("\"status\": \"not_joined\"", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void AiflowErrorIsOneLineAndExitOne()
    {
        var (code, stdout, stderr) = Run("amend", "nope", "text");
        Assert.Equal(1, code);
        Assert.Equal(string.Empty, stdout);
        Assert.Equal("takt: task nope is not found\n", stderr);
    }

    [Fact]
    public void FileThatCannotBeReadIsOneLineToo()
    {
        Add("a");
        var (code, _, stderr) = Run("report", "a", "--role", "planner", "--status", "started", "--details-file", "missing.md");
        Assert.Equal(1, code);
        Assert.StartsWith("takt: ", stderr);
        Assert.Contains("missing.md", stderr);
        Assert.False(File.Exists(Path.Combine(Store.Runs, "a", "report.json")));
    }

    [Fact]
    public void StatusIntakeRulesPrintsTheIntakeRules()
    {
        var (code, stdout, stderr) = Run("status", "--intake-rules");
        Assert.Equal(0, code);
        Assert.Equal(string.Empty, stderr);
        Assert.Equal(Run("intake-rules").Out, stdout);
        Assert.Contains("(the user's last message in this chat)", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void HubCarveOutGoesBeforeTheParser()
    {
        // `up --hub` takes host arguments the parser does not know, also -h, and needs no repository
        RepoRoot = () => throw new AiflowError("not a git repository");
        Assert.Equal(0, Run("up", "--hub", "-h", "--environment", "Production").Code);
        Assert.Equal(["-h", "--environment", "Production"], HubRuns[^1]);
        // without --hub the parser answers
        var help = Run("up", "-h");
        Assert.Equal(0, help.Code);
        Assert.StartsWith("Usage: takt up [options]\n", help.Out);
        Assert.Single(HubRuns);
        // --hub somewhere else than after `up` is not the hub
        Assert.Equal(2, Run("status", "--hub").Code);
        Assert.Single(HubRuns);
    }

    [Fact]
    public void ServeSplitsTheCommandAtTheDoubleDash()
    {
        // the options after "--" belong to the process: the parser does not see them
        var (code, _, stderr) = Run("serve", "a", "--name", "web", "--", "npm", "run", "dev", "--port", "{port}", "--host");
        Assert.Equal(1, code);
        Assert.Equal("takt: no task a\n", stderr);
        // before "--" the parser checks the options as usual
        var mistake = Run("serve", "a", "--name", "web", "--host");
        Assert.Equal(2, mistake.Code);
        Assert.EndsWith("takt: error: unrecognized arguments: --host\n", mistake.Err);
    }

    [Fact]
    public void ReviewHelpComesFromTheParser()
    {
        var (code, stdout, stderr) = Run("review", "-h");
        Assert.Equal(0, code);
        Assert.Equal(string.Empty, stderr);
        // the help of the parser, not of ReviewRound.Main
        Assert.Equal(
            "Usage: takt review --pr PR [options]\n\none review round of a PR\n\nOptions:\n  -h, --help  show this help message and exit\n  --pr PR     pull request number\n",
            stdout);
    }

    [Theory]
    [InlineData(new[] { "ui", "--demo", "--port", "8766" }, false)]
    [InlineData(new[] { "--help" }, false)]
    [InlineData(new[] { "-h" }, false)]
    [InlineData(new[] { "-?" }, false)]
    [InlineData(new[] { "status", "--help" }, false)]
    [InlineData(new[] { "--version" }, false)]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "status" }, true)]
    [InlineData(new[] { "up" }, true)]
    [InlineData(new[] { "ui" }, true)]
    public void ShouldMigrateHome_SkipsDemoAndHelpFlags(string[] args, bool expected)
    {
        Assert.Equal(expected, Cli.ShouldMigrateHome(args));
    }

    [Fact]
    public void MigrateHomeCommand_ExitsZeroOnSuccessAndOneWithStderrWithoutDialogOnDeferred()
    {
        MigrateHome = _ => new HomeMigrationOutcome(HomeMigrationResult.Moved);
        var ok = Run("migrate-home");
        Assert.Equal(0, ok.Code);
        Assert.Equal(string.Empty, ok.Err);
        Assert.Empty(ErrorDialogs);

        MigrateHome = _ => new HomeMigrationOutcome(HomeMigrationResult.Deferred, "locked by opencode");
        var deferred = Run("migrate-home");
        Assert.Equal(1, deferred.Code);
        Assert.Equal("locked by opencode\n", deferred.Err);
        Assert.Empty(ErrorDialogs);
    }

    [Theory]
    [InlineData("up --open")]
    [InlineData("desktop open")]
    [InlineData("ui --open")]
    [InlineData("")]
    public void DeferredMigration_ShowsErrorDialogOnHeadlessGuiLaunches(string commandLine)
    {
        var args = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        StderrIsInteractiveConsole = false;
        MigrateHome = _ => new HomeMigrationOutcome(HomeMigrationResult.Deferred, "migration blocked");

        var (code, _, stderr) = Run(args);

        Assert.Equal(1, code);
        Assert.Equal("migration blocked\n", stderr);
        var dialog = Assert.Single(ErrorDialogs);
        Assert.Equal("Takt", dialog.Title);
        Assert.Equal("migration blocked", dialog.Message);
    }

    [Fact]
    public void DeferredMigration_SkipsErrorDialogInInteractiveTerminalOrNonGuiCommand()
    {
        MigrateHome = _ => new HomeMigrationOutcome(HomeMigrationResult.Deferred, "migration blocked");

        StderrIsInteractiveConsole = true;
        var interactive = Run("up", "--open");
        Assert.Equal(1, interactive.Code);
        Assert.Equal("migration blocked\n", interactive.Err);
        Assert.Empty(ErrorDialogs);

        StderrIsInteractiveConsole = false;
        var nonGui = Run("status");
        Assert.Equal(1, nonGui.Code);
        Assert.Equal("migration blocked\n", nonGui.Err);
        Assert.Empty(ErrorDialogs);
    }
}
