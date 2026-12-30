using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Service.CliTools;

namespace Aiflow.Service.Tests;

/// <summary>
/// Custom agent CLIs of the «Tools» card, static helpers, wizard completion, upgrade prompts, and remote guards.
/// </summary>
public sealed class CliToolsTests : PanelCase
{
    private readonly Dictionary<string, Func<IReadOnlyList<string>, ProcessResult>> _answers = [];
    private readonly List<string> _calls = [];

    public CliToolsTests()
    {
        Seams = Seams with
        {
            Run = (cmd, cwd, timeout, env) =>
            {
                var line = string.Join(' ', cmd);
                lock (_calls)
                {
                    _calls.Add(line);
                }

                return _answers.TryGetValue(line, out var answer) ? answer(cmd) : new ProcessResult(cmd, 0, string.Empty, string.Empty);
            },
        };
    }

    private void Answer(string line, string stdout = "", int exit = 0) =>
        _answers[line] = cmd => new ProcessResult(cmd, exit, stdout, exit == 0 ? string.Empty : "not signed in");

    private static JsonObject Row(JsonObject tools, string id) =>
        tools["tools"]!.AsArray().OfType<JsonObject>().Single(t => JsonRead.AsString(t["id"]) == id);

    [Fact]
    public void A_failing_models_command_is_refused_on_add_and_shown_in_the_row_later()
    {
        Programs.Add("aider");
        var actions = Actions(Seams);
        Answer("aider --list-models", exit: 1);

        var (status, body) = Run("add_tool", new JsonObject
        {
            ["name"] = "Aider",
            ["run"] = "aider --message-file {prompt}",
            ["models"] = "aider --list-models",
        }, actions: actions);
        Assert.Equal((400, "models"), (status, (string)body["field"]!));
        Assert.Contains("aider --list-models: exit 1", (string)body["error"]!);

        Answer("aider --list-models", "gpt-5\n");
        (status, body) = Run("add_tool", new JsonObject
        {
            ["name"] = "Aider",
            ["run"] = "aider --message-file {prompt}",
            ["models"] = "aider --list-models",
        }, actions: actions);
        Assert.Equal(200, status);
        Assert.Equal(["gpt-5"], Row(body, "custom-aider")["models"]!.AsArray().Select(m => (string)m!));

        Answer("aider --list-models", exit: 1);
        (status, body) = Run("refresh_tool_models", new JsonObject { ["id"] = "custom-aider" }, actions: actions);
        Assert.Equal(200, status);
        var row = Row(body, "custom-aider");
        Assert.Empty(row["models"]!.AsArray());
        Assert.Contains("aider --list-models: exit 1", (string)row["models_error"]!);
    }

    [Theory]
    [InlineData("codex-cli 0.46.0", "0.46.0")]
    [InlineData("v1.2.3-beta.1 (build)", "1.2.3-beta.1")]
    [InlineData("nightly", "nightly")]
    [InlineData("", null)]
    public void The_version_is_the_first_dotted_number(string output, string? version) =>
        Assert.Equal(version, CliDetector.VersionOf(output));

    [Fact]
    public void An_added_cli_gets_two_letters_for_its_icon()
    {
        Assert.Equal("MT", CliDetector.Abbr("my tool"));
        Assert.Equal("AI", CliDetector.Abbr("aider"));
    }

    [Fact]
    public void An_added_cli_is_checked_field_by_field_then_written_and_removed()
    {
        var actions = Actions(Seams);

        var (status, body) = Run("add_tool", new JsonObject { ["name"] = "Aider", ["run"] = "aider --yes" }, actions: actions);
        Assert.Equal((400, "run"), (status, (string)body["field"]!));

        (status, body) = Run("add_tool", new JsonObject { ["name"] = "Aider", ["run"] = "aider --message-file {prompt}" }, actions: actions);
        Assert.Equal((400, "run"), (status, (string)body["field"]!));
        Assert.Contains("aider", (string)body["error"]!);

        Programs.Add("aider");
        (status, body) = Run("add_tool", new JsonObject { ["name"] = "Aider", ["run"] = "aider --message-file {prompt}" }, actions: actions);
        Assert.Equal(200, status);
        Assert.Equal("custom-aider", (string)body["id"]!);
        var row = Row(body, "custom-aider");
        Assert.Equal(CliStates.Ok, (string)row["state"]!);
        Assert.True((bool)row["custom"]!);

        (status, body) = Run("add_tool", new JsonObject { ["name"] = "aider", ["run"] = "aider {prompt}" }, actions: actions);
        Assert.Equal((400, "name"), (status, (string)body["field"]!));
        Assert.False((bool)row["session"]!);

        (status, _) = Run("remove_tool", new JsonObject { ["id"] = "claude" }, actions: actions);
        Assert.Equal(400, status);

        (status, body) = Run("remove_tool", new JsonObject { ["id"] = "custom-aider" }, actions: actions);
        Assert.Equal(200, status);
        Assert.DoesNotContain(body["tools"]!.AsArray(), t => (string)t!["id"]! == "custom-aider");
        Assert.Empty(CliToolConfig.Customs(GlobalSettings.ReadTools()));
    }

    [Fact]
    public void An_added_cli_with_a_continuation_command_can_run_the_session_roles()
    {
        Programs.Add("mycli");
        var actions = Actions(Seams);
        JsonObject Add(string resume, string re) => new()
        {
            ["name"] = "MyCli",
            ["run"] = "mycli --file {prompt}",
            ["resume"] = resume,
            ["session_re"] = re,
        };

        var (status, body) = Run("add_tool", Add("mycli --resume {session} --file {prompt}", string.Empty), actions: actions);
        Assert.Equal((400, "session_re"), (status, (string)body["field"]!));

        (status, body) = Run("add_tool", Add("mycli --resume {session} --file {prompt}", "session: ([0-9a-f]+)"), actions: actions);
        Assert.Equal(200, status);
        var row = Row(body, "custom-mycli");
        Assert.True((bool)row["session"]!);
        Assert.Equal("mycli --resume {session} --file {prompt}", (string)row["resume"]!);
        Assert.Equal("session: ([0-9a-f]+)", Assert.Single(CliToolConfig.Customs(GlobalSettings.ReadTools())).SessionRe);
    }

    [Fact]
    public void Later_in_the_wizard_only_marks_the_setup_done()
    {
        var (status, _) = Run("finish_tools_setup", actions: Actions(Seams));

        Assert.Equal(200, status);
        Assert.True(GlobalSettings.ToolsSetupDone());
        Assert.Empty(GlobalSettings.ReadTools());
    }

    [Fact]
    public void The_remote_panel_is_refused_the_tool_actions()
    {
        foreach (var action in new[] { "get_tools", "set_tool", "add_tool", "tool_login", "finish_tools_setup" })
        {
            var (status, _) = Run(action, origin: "remote:bob", actions: Actions(Seams));
            Assert.Equal(403, status);
        }
    }

    [Fact]
    public void Get_tools_emits_upgrade_prompts_for_missing_role_and_enabled_tools_only()
    {
        // Only an installed-but-disabled claude plugin is in the registry (FindAny != null, Find == null)
        CliRegistry.Current = new CliRegistry([Aiflow.Testing.TestCliPlugins.ClaudeDescriptor(enabled: false)]);
        AiflowJson.Write(Path.Combine(Root, ".aiflow", "config.json"), new JsonObject
        {
            ["reviewer_tool"] = "opencode",
            ["worker_tool"] = "claude",
        });
        GlobalSettings.EditTools(tools =>
        {
            tools["codex"] = new JsonObject { ["enabled"] = true };
            tools["qwen"] = new JsonObject { ["enabled"] = false };
            tools["custom-aider"] = CliToolConfig.Entry(new CustomCli("custom-aider", "Aider", "aider {prompt}", null, true));
            return null;
        });

        var (status, body) = Run("get_tools", actions: Actions(Seams));

        Assert.Equal(200, status);
        var rows = body["tools"]!.AsArray().OfType<JsonObject>().ToList();

        // (a) *_tool-configured missing CLI -> upgrade_prompt with non-empty used_by
        var opencode = rows.Single(r => JsonRead.AsString(r["id"]) == "opencode");
        Assert.True(JsonRead.Truthy(opencode["upgrade_prompt"]));
        Assert.NotEmpty(opencode["used_by"]!.AsArray());

        // (b) tools.<id>.enabled: true only (not used by any role) -> upgrade_prompt with used_by: []
        var codex = rows.Single(r => JsonRead.AsString(r["id"]) == "codex");
        Assert.True(JsonRead.Truthy(codex["upgrade_prompt"]));
        Assert.Empty(codex["used_by"]!.AsArray());

        // (c) No upgrade prompt for enabled: false, custom-*, or installed-but-disabled plugin (FindAny != null)
        Assert.DoesNotContain(rows, r => JsonRead.AsString(r["id"]) == "qwen");
        Assert.DoesNotContain(rows, r => JsonRead.AsString(r["id"]) == "claude" && JsonRead.Truthy(r["upgrade_prompt"]));
        var custom = rows.Single(r => JsonRead.AsString(r["id"]) == "custom-aider");
        Assert.False(JsonRead.Truthy(custom["upgrade_prompt"]));
    }

    [Fact]
    public void Home_trusted_distinguishes_untrusted_from_other_launch_errors()
    {
        var actions = Actions(Seams);

        // Code == "untrusted" / Trusted == false -> home_trusted: false
        CliBridge.Current = new Aiflow.Testing.TestCliPlugins.FakeBridge((_, method, _) => method == "cli.check_launch"
            ? new JsonObject { ["ok"] = false, ["trusted"] = false, ["code"] = "untrusted", ["error"] = "Workspace not trusted." }
            : new JsonObject { ["ok"] = true });
        var (s1, b1) = Run("home_trusted", new JsonObject(), actions: actions);
        Assert.Equal((200, false), (s1, (bool)b1["trusted"]!));

        // Missing/old CLI (Ok == false, null Trusted/Code) -> home_trusted stays true
        CliBridge.Current = new Aiflow.Testing.TestCliPlugins.FakeBridge((_, method, _) => method == "cli.check_launch"
            ? new JsonObject { ["ok"] = false, ["error"] = "Claude Code 2.1.0 is too old" }
            : new JsonObject { ["ok"] = true });
        var (s2, b2) = Run("home_trusted", new JsonObject(), actions: actions);
        Assert.Equal((200, true), (s2, (bool)b2["trusted"]!));
    }

    [Fact]
    public void PluginCliModels_passes_work_folder_caches_for_600s_and_uses_95s_timeout()
    {
        Assert.True(Aiflow.Service.Desktop.PluginCliModels.CallTimeoutSeconds >= 90);
        Assert.Equal(600, Aiflow.Service.Desktop.PluginCliModels.TtlSeconds);

        var workFolders = new List<string?>();
        var bridge = new Aiflow.Testing.TestCliPlugins.FakeBridge((_, method, payload) =>
        {
            if (method == "cli.models")
            {
                workFolders.Add(JsonRead.AsString(payload?["work_folder"]));
                return new JsonObject
                {
                    ["models"] = new JsonArray(
                        new JsonObject { ["id"] = "openai/gpt-5", ["name"] = "GPT-5" },
                        new JsonObject { ["id"] = "anthropic/claude-sonnet", ["name"] = "Claude Sonnet" }),
                };
            }

            return new JsonObject { ["ok"] = true };
        });

        var cache = new Aiflow.Service.Desktop.PluginCliModels("opencode", Root, Seams, bridge);
        var (items1, err1) = cache.Get();
        Assert.Equal(string.Empty, err1);
        Assert.Equal(["openai/gpt-5", "anthropic/claude-sonnet"], items1);
        Assert.Equal([Root], workFolders);

        // Cached within 600 s TTL
        Clock.Now = Clock.Now.AddSeconds(599);
        var (items2, _) = cache.Get();
        Assert.Equal(items1, items2);
        Assert.Single(workFolders);

        // Expires after 600 s TTL
        Clock.Now = Clock.Now.AddSeconds(2);
        cache.Get();
        Assert.Equal(2, workFolders.Count);

        // Empty when opencode plugin is absent
        CliRegistry.Current = CliRegistry.Empty;
        var (empty, emptyErr) = cache.Get(refresh: true);
        Assert.Empty(empty);
        Assert.Equal(string.Empty, emptyErr);
    }
}
