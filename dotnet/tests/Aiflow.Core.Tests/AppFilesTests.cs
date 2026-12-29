namespace Aiflow.Core.Tests;

/// <summary>The texts built into the app: the same as their files in the repository, and written for the sessions.</summary>
public sealed class AppFilesTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("aiflow-appfiles-").FullName;

    public void Dispose() => Directory.Delete(_home, recursive: true);

    public static TheoryData<string> Names => [.. AppFiles.Names];

    [Fact]
    public void Every_text_the_sessions_need_is_built_in()
    {
        Assert.Contains(AppFiles.PlannerPlan, AppFiles.Names);
        Assert.Contains(AppFiles.PlannerTalk, AppFiles.Names);
        Assert.Contains(AppFiles.Worker, AppFiles.Names);
        Assert.Contains(AppFiles.Intake, AppFiles.Names);
        Assert.Contains("templates/ci.yml", AppFiles.Names);
        Assert.Contains("templates/settings.json", AppFiles.Names);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Built_in_text_equals_its_source(string name)
    {
        Assert.Equal(File.ReadAllText(Source(name)), AppFiles.Text(name));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void File_for_a_session_is_written_under_the_version_folder(string name)
    {
        var path = AppFiles.FilePath(name, _home);

        Assert.Equal(Path.Combine([_home, "app", BuildInfo.Current, .. name.Split('/')]), path);
        Assert.Equal(AppFiles.Text(name), File.ReadAllText(path));
        Assert.Equal(path, AppFiles.FilePath(name, _home));
    }

    [Fact]
    public void Home_skill_is_written_where_claude_finds_project_skills()
    {
        var path = AppFiles.HomeSkillPath(_home);

        Assert.Equal(Path.Combine(_home, ".claude", "skills", "takt-home", "SKILL.md"), path);
        var text = File.ReadAllText(path);
        Assert.Equal(AppFiles.Text(AppFiles.HomeSkill), text);
        Assert.StartsWith("---\nname: takt-home\n", text.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public void Changed_home_skill_is_written_again()
    {
        var path = AppFiles.HomeSkillPath(_home);
        File.WriteAllText(path, "old text");

        AppFiles.HomeSkillPath(_home);

        Assert.Equal(AppFiles.Text(AppFiles.HomeSkill), File.ReadAllText(path));
    }

    [Fact]
    public void Unknown_text_is_an_error()
    {
        Assert.Throws<AiflowError>(() => AppFiles.Text("prompts/none.md"));
    }

    [Fact]
    public void Every_file_of_the_plugin_folders_for_other_clis_is_built_in()
    {
        var plugin = Path.Combine(RepoRoot, "plugins", "takt");
        var expected = new[] { "skills", "cli" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(plugin, folder), "*", SearchOption.AllDirectories)
                .Select(f => (folder == "skills" ? "plugin/skills/" : "plugin/")
                    + Path.GetRelativePath(Path.Combine(plugin, folder), f).Replace('\\', '/')))
            .Order(StringComparer.Ordinal);

        Assert.Equal(expected, AppFiles.Names.Where(n => n.StartsWith("plugin/", StringComparison.Ordinal)));
        Assert.Contains("plugin/codex/.agents/plugins/marketplace.json", AppFiles.Names); // dot folders too
        Assert.Contains("plugin/codex/takt/.codex-plugin/plugin.json", AppFiles.Names);
        Assert.Contains(AppFiles.PluginContext, AppFiles.Names);
    }

    [Theory]
    [InlineData("codex", "takt/mcp.json")]
    [InlineData("gemini", "gemini-extension.json")]
    public void Every_cli_manifest_starts_the_aiflow_mcp_server(string tool, string file)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(AppFiles.Text($"plugin/{tool}/{file}"))!;

        var server = json["mcpServers"]!["takt"]!;
        Assert.Equal("takt", (string?)server["command"]);
        Assert.Equal(["mcp"], server["args"]!.AsArray().Select(a => (string?)a));
    }

    [Theory]
    [InlineData("codex", "takt/hooks/hooks.json")]
    [InlineData("gemini", "hooks/hooks.json")]
    public void Every_plugin_hook_names_its_cli_and_the_plugin_flag(string tool, string file)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(AppFiles.Text($"plugin/{tool}/{file}"))!;

        var commands = json["hooks"]!.AsObject()
            .SelectMany(e => e.Value!.AsArray())
            .SelectMany(m => m!["hooks"]!.AsArray())
            .Select(h => (string)h!["command"]!)
            .ToList();
        Assert.NotEmpty(commands);
        Assert.All(commands, c => Assert.Matches($"^takt hook (inbox|prompt|search-guard|session-end) --cli {tool} --plugin$", c));
        Assert.Equal(["inbox", "prompt", "search-guard", "session-end"],
            commands.Select(c => c.Split(' ')[2]).Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Plugin_files_of_a_folder_are_named_relative_to_it()
    {
        var codex = AppFiles.PluginFiles("codex").ToList();

        Assert.Contains(("plugin/codex/takt/mcp.json", "takt/mcp.json"), codex);
        Assert.Contains(("plugin/skills/intake/SKILL.md", "intake/SKILL.md"), AppFiles.PluginFiles("skills"));
        Assert.DoesNotContain(codex, f => f.Name.StartsWith("plugin/skills/", StringComparison.Ordinal));
    }

    // the planner and the interactive session ask the user through the card of the chat; the worker reports blocked
    [Theory]
    [InlineData("planner", false)]
    [InlineData("session", false)]
    [InlineData("worker", true)]
    public void Only_the_worker_has_no_question_tool(string agent, bool forbidden)
    {
        var line = File.ReadLines(Path.Combine(RepoRoot, "plugins", "takt", "agents", $"{agent}.md"))
            .First(l => l.StartsWith("disallowedTools:", StringComparison.Ordinal));

        Assert.Equal(forbidden, line.Contains("AskUserQuestion", StringComparison.Ordinal));
    }

    // a request for a protected path is data of the report: words about it show no button
    [Theory]
    [InlineData("plugins/takt/agents/worker.md")]
    [InlineData("plugins/takt/agents/session.md")]
    [InlineData("plugins/takt/agents/designer.md")]
    [InlineData("dotnet/src/Aiflow.Core/AppFiles/prompts/planner-plan.md")]
    public void Agent_texts_ask_for_a_protected_path_with_the_option(string file)
    {
        var text = File.ReadAllText(Path.Combine([RepoRoot, .. file.Split('/')]));

        Assert.Contains("--paths '<glob>'", text, StringComparison.Ordinal);
        Assert.DoesNotContain("protected path <glob>", text, StringComparison.Ordinal);
    }

    private static readonly Lazy<string> RepoRootValue = new(() =>
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "dotnet", "Aiflow.slnx"))
                && Directory.Exists(Path.Combine(dir.FullName, "plugins", "takt")))
            {
                return dir.FullName;
            }
        }

        return RepoPaths.Root;
    });

    private static string RepoRoot => RepoRootValue.Value;

    // the worker, the skills and the overlays for other CLIs are the plugin's own files; the rest lives with the app
    private static string Source(string name) => name.StartsWith("plugin/skills/", StringComparison.Ordinal)
        ? Path.Combine([RepoRoot, "plugins", "takt", .. name["plugin/".Length..].Split('/')])
        : name.StartsWith("plugin/", StringComparison.Ordinal)
        ? Path.Combine([RepoRoot, "plugins", "takt", "cli", .. name["plugin/".Length..].Split('/')])
        : name.StartsWith("agents/", StringComparison.Ordinal)
        ? Path.Combine([RepoRoot, "plugins", "takt", .. name.Split('/')])
        : Path.Combine([RepoRoot, "dotnet", "src", "Aiflow.Core", "AppFiles", .. name.Split('/')]);
}
