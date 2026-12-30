using System.Text;
using Aiflow.Core.CliTools;
using Aiflow.Hooks;
using Aiflow.Testing;

namespace Aiflow.Tests.Hooks;

[Collection(ProcessStateCollection.Name)]
public sealed class GitHookCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aiflow-git-hook-").FullName;
    private readonly CliRegistry _savedRegistry = CliRegistry.Current;

    public GitHookCommandTests() => CliRegistry.Current = TestCliPlugins.DefaultRegistry();

    public void Dispose()
    {
        CliRegistry.Current = _savedRegistry;
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private string WriteMsg(string content)
    {
        var path = Path.Combine(_dir, "COMMIT_EDITMSG");
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    [Fact]
    public void Prepare_commit_msg_appends_coauthor_trailer()
    {
        var path = WriteMsg("Add feature\n");
        var coAuthor = CoAuthor.Format("codex", "gpt-5.4")!;
        var env = new Dictionary<string, string?> { [CoAuthor.EnvVariable] = coAuthor };

        var code = GitHookCommand.Run(["prepare-commit-msg", path, "message"], name => env.GetValueOrDefault(name));

        Assert.Equal(0, code);
        Assert.Equal($"Add feature\n\nCo-Authored-By: {coAuthor}\n", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public void Prepare_commit_msg_skips_when_skip_env_is_set()
    {
        var path = WriteMsg("start: task-1\n");
        var coAuthor = CoAuthor.Format("codex", "gpt-5.4")!;
        var env = new Dictionary<string, string?>
        {
            [CoAuthor.EnvVariable] = coAuthor,
            [CoAuthor.SkipEnvVariable] = "1",
        };

        var code = GitHookCommand.Run(["prepare-commit-msg", path, "message"], name => env.GetValueOrDefault(name));

        Assert.Equal(0, code);
        Assert.Equal("start: task-1\n", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public void Prepare_commit_msg_appends_coauthor_trailer_from_legacy_env()
    {
        var path = WriteMsg("Legacy env commit\n");
        var coAuthor = CoAuthor.Format("codex", "gpt-5.4")!;
        var env = new Dictionary<string, string?> { [CoAuthor.LegacyEnvVariable] = coAuthor };

        var code = GitHookCommand.Run(["prepare-commit-msg", path, "message"], name => env.GetValueOrDefault(name));

        Assert.Equal(0, code);
        Assert.Equal($"Legacy env commit\n\nCo-Authored-By: {coAuthor}\n", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public void Prepare_commit_msg_skips_when_legacy_skip_env_is_set()
    {
        var path = WriteMsg("start: task-2\n");
        var coAuthor = CoAuthor.Format("codex", "gpt-5.4")!;
        var env = new Dictionary<string, string?>
        {
            [CoAuthor.LegacyEnvVariable] = coAuthor,
            [CoAuthor.LegacySkipEnvVariable] = "1",
        };

        var code = GitHookCommand.Run(["prepare-commit-msg", path, "message"], name => env.GetValueOrDefault(name));

        Assert.Equal(0, code);
        Assert.Equal("start: task-2\n", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public void Prepare_commit_msg_skips_merge_commits()
    {
        var path = WriteMsg("Merge branch 'master'\n");
        var coAuthor = CoAuthor.Format("opencode", "deepseek")!;
        var env = new Dictionary<string, string?> { [CoAuthor.EnvVariable] = coAuthor };

        var code = GitHookCommand.Run(["prepare-commit-msg", path, "merge"], name => env.GetValueOrDefault(name));

        Assert.Equal(0, code);
        Assert.Equal("Merge branch 'master'\n", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public void Unknown_hook_or_missing_file_exits_zero()
    {
        var env = new Dictionary<string, string?> { [CoAuthor.EnvVariable] = CoAuthor.Format("opencode", "m") };

        Assert.Equal(0, GitHookCommand.Run([], name => env.GetValueOrDefault(name)));
        Assert.Equal(0, GitHookCommand.Run(["unknown-hook", Path.Combine(_dir, "missing")], name => env.GetValueOrDefault(name)));
        Assert.Equal(0, GitHookCommand.Run(["prepare-commit-msg", Path.Combine(_dir, "missing")], name => env.GetValueOrDefault(name)));
    }

    [Fact]
    public void Cli_dispatches_git_hook_without_requiring_a_repo()
    {
        var path = WriteMsg("Commit via Cli\n");
        var prev = Environment.GetEnvironmentVariable(CoAuthor.EnvVariable);
        var coAuthor = CoAuthor.Format("codex", "gpt-5.4")!;
        try
        {
            Environment.SetEnvironmentVariable(CoAuthor.EnvVariable, coAuthor);
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var seams = new CliSeams { RepoRoot = () => throw new InvalidOperationException("must not look up repo") };

            var code = Cli.Run(["git-hook", "prepare-commit-msg", path], Stream.Null, stdout, stderr, seams);

            Assert.Equal(0, code);
            Assert.Equal(string.Empty, stderr.ToString());
            Assert.Equal($"Commit via Cli\n\nCo-Authored-By: {coAuthor}\n", File.ReadAllText(path, new UTF8Encoding(false)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(CoAuthor.EnvVariable, prev);
        }
    }
}
