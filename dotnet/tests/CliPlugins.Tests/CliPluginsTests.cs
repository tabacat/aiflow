using Aiflow.Plugin.Cli;
using Aiflow.PluginHost;
using CliAntigravity;
using CliClaude;
using CliCodex;
using CliCursor;
using CliOpencode;
using CliQwen;
using Xunit;

namespace CliPlugins.Tests;

public sealed class CliPluginsTests
{
    [Theory]
    [InlineData("CliQwen")]
    [InlineData("CliAntigravity")]
    [InlineData("CliCursor")]
    [InlineData("CliClaude")]
    [InlineData("CliOpencode")]
    [InlineData("CliCodex")]
    public void BuiltPlugin_PassesPluginCheck(string projectName)
    {
        var repoRoot = FindRepoRoot();
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var binDir = Path.Combine(repoRoot, "dotnet", "app-plugins", projectName, "bin", config, "net10.0");
        Assert.True(Directory.Exists(binDir), $"Expected build output at {binDir}");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exit = PluginCheck.Run(binDir, stdout, stderr);
        Assert.True(exit == 0, $"PluginCheck failed for {projectName}:\nSTDOUT: {stdout}\nSTDERR: {stderr}");
        Assert.Contains("plugin: ok ", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliQwen_TranslatesHooks()
    {
        var plugin = new CliQwenPlugin();
        var res = await plugin.HookInAsync(new CliHookInRequest
        {
            Event = "search-guard",
            PayloadJson = """{"tool_name":"run_shell_command","tool_input":{"command":"rg foo"}}""",
            SessionId = "qwen-123",
        }, CancellationToken.None);

        Assert.False(res.PassThrough);
        Assert.Contains("\"Bash\"", res.CanonicalJson);
        Assert.Contains("\"qwen-123\"", res.CanonicalJson);
    }

    [Theory]
    [InlineData("aiflow status", true)]
    [InlineData("aiflow report task-1 --role worker --status done", true)]
    [InlineData("aiflow status && aiflow review --pr 12", true)]
    [InlineData("aiflow status && rm -rf /", false)]
    [InlineData("aiflow status > /tmp/out", false)]
    [InlineData("aiflow status | cat", false)]
    [InlineData("aiflow approve task-1", false)]
    public void CliAntigravity_PermissionTokenizer(string command, bool expected)
    {
        Assert.Equal(expected, AntigravitySessionAdapter.IsAllowedAiflowPermission(command, null));
    }

    [Fact]
    public void CliCursor_OffloadsLongPromptsToFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aiflow-cursor-prompt-{Guid.NewGuid():N}");
        try
        {
            Assert.Equal("short", CursorSessionAdapter.PreparePrompt("short", dir));

            var longText = new string('x', CursorSessionAdapter.InlinePromptLimit + 100);
            var result = CursorSessionAdapter.PreparePrompt(longText, dir);
            Assert.Contains("Read the full instructions from ", result);
            var files = Directory.GetFiles(dir, "cursor-prompt-*.md");
            Assert.Single(files);
            Assert.Equal(longText, File.ReadAllText(files[0]));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CliClaude_ReturnsFixedModels()
    {
        var plugin = new CliClaudePlugin();
        var models = await plugin.ModelsAsync(new CliModelsRequest(), CancellationToken.None);
        Assert.Equal("sonnet", models.DefaultModel);
        Assert.Contains(models.Models, m => m.Id == "opus");
    }

    [Fact]
    public async Task CliCodex_TranslatesApplyPatchAndShellHooks()
    {
        var plugin = new CliCodexPlugin();
        var patchRes = await plugin.HookInAsync(new CliHookInRequest
        {
            Event = "search-guard",
            PayloadJson = """{"tool_name":"apply_patch"}""",
            SessionId = "codex-1",
        }, CancellationToken.None);
        Assert.Contains("\"Edit\"", patchRes.CanonicalJson);

        var shellRes = await plugin.HookInAsync(new CliHookInRequest
        {
            Event = "search-guard",
            PayloadJson = """{"tool_name":"exec_command"}""",
            SessionId = "codex-1",
        }, CancellationToken.None);
        Assert.Contains("\"Bash\"", shellRes.CanonicalJson);
    }

    [Fact]
    public void CliOpencode_PluginInstantiates()
    {
        var plugin = new CliOpencodePlugin();
        Assert.NotNull(plugin);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "dotnet", "Aiflow.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Could not locate repo root");
    }
}
