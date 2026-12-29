using System.Text.Json.Nodes;
using Aiflow.Core.CliTools;
using Aiflow.Tools.Sessions;

namespace Aiflow.Tools.Tests;

/// <summary>The sessions of a run of a plugin agent: the rights and the server that each CLI gets, and that they stay.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class RunSessionTests : IDisposable
{
    private const string Secret = "5ec4e7";

    private readonly TempEnv _env = new();
    private readonly string _root;

    public RunSessionTests()
    {
        _root = Path.Combine(_env.Dir, "repo");
        Directory.CreateDirectory(_root);
        _env.Trust(_root);
        Opencode.ForgetMajors();
    }

    public void Dispose()
    {
        Opencode.ForgetMajors();
        _env.Dispose();
    }

    private FakeAgentCli Fake(string tool, string version = "1.19.5") =>
        new(tool, _root, custom: FakeAgentCli.MyCli) { OpencodeVersion = version, Tracked = false };

    private static SessionRun Run(string access, string task = "paint") => new(access, task, Secret, 90);

    private static LaunchSpec Spec(string access) => new()
    {
        Agent = "aiflow:worker",
        Name = "analyst: paint",
        Prompt = "do it",
        System = "Look for ideas.",
        Mode = "acceptEdits",
        Dirs = ["C:/other"],
        Run = Run(access),
    };

    private static (string Sid, JsonObject Launch) Start(FakeAgentCli fake, string access)
    {
        var (sid, output) = fake.Cli.Launch(Spec(access));
        Assert.True(sid is not null, output);
        return (sid!, (JsonObject)fake.Turns.Last()["launch"]!);
    }

    private static List<string> Texts(JsonNode? list) => [.. ((JsonArray)list!).Select(x => JsonRead.Str(x))];

    private static JsonObject File(string sid, string name) =>
        (JsonObject)AiflowJson.Read(Path.Combine(HostedSessions.JobDir(sid), name))!;

    // the environment of the MCP server: where the run is and the proof that the call is from its session
    private void IsEnvironment(JsonNode? env) => Assert.Equal(
        new JsonObject
        {
            ["AIFLOW_HOME"] = _env.AiflowHome,
            ["AIFLOW_RUN_ROOT"] = _root,
            ["AIFLOW_RUN_TASK"] = "paint",
            ["AIFLOW_RUN_SECRET"] = Secret,
        }.ToJsonString(), env!.ToJsonString());

    private void IsClaudeServer(JsonNode options)
    {
        var (name, server) = Assert.Single((JsonObject)options["mcpServers"]!);
        Assert.Equal("aiflow_run", name);
        Assert.Equal(("stdio", "aiflow", 125_000L), (JsonRead.Str(server!["type"]), JsonRead.Str(server["command"]), JsonRead.Int(server["timeout"])));
        Assert.Equal(["agent-mcp"], Texts(server["args"]));
        IsEnvironment(server["env"]);
    }

    [Fact]
    public void Claude_that_only_reads_has_three_tools_and_its_server_and_no_settings()
    {
        var (_, launch) = Start(Fake(CliCatalog.Claude), AgentAccess.Read);

        var options = (JsonObject)launch["claude"]!;
        Assert.Equal("dontAsk", JsonRead.Str(options["permissionMode"]));
        Assert.Equal(["Read", "Grep", "Glob"], Texts(options["tools"]));
        Assert.Equal(["mcp__aiflow_run"], Texts(options["allowedTools"])); // a rule for Read would open the whole disk
        var denied = Texts(options["disallowedTools"]);
        Assert.All(["Bash", "PowerShell", "Edit", "Write", "NotebookEdit", "WebFetch", "WebSearch", "Task", "Agent", "Skill", "ToolSearch"],
            tool => Assert.Contains(tool, denied));
        Assert.Empty(denied.Intersect(["Read", "Grep", "Glob"]));
        Assert.Empty(Assert.IsType<JsonArray>(options["settingSources"]));
        Assert.True((bool)options["strictMcpConfig"]!);
        Assert.False(options.ContainsKey("additionalDirectories"));
        Assert.False(options.ContainsKey("agent"));
        Assert.Equal(("1", "false"), (JsonRead.Str(launch["env"]!["CLAUDE_CODE_DISABLE_AUTO_MEMORY"]), JsonRead.Str(launch["env"]!["ENABLE_TOOL_SEARCH"])));
        IsClaudeServer(options);
    }

    [Fact]
    public void Claude_that_writes_is_a_worker_with_the_server_of_the_run()
    {
        var fake = Fake(CliCatalog.Claude);
        var (sid, launch) = Start(fake, AgentAccess.Write);
        var plain = fake.Cli.Launch(Spec(AgentAccess.Write) with { Run = null, Agent = null }).Sid!;
        var worker = (JsonObject)fake.Turns.Last()["launch"]!["claude"]!;

        var options = (JsonObject)launch["claude"]!;
        IsClaudeServer(options);
        Assert.Equal(["mcp__aiflow_run"], Texts(options["allowedTools"]));
        Assert.Equal(["mcp__plugin_aiflow_aiflow"], Texts(options["disallowedTools"])); // the plugin brings it with the hooks
        // the rest is the launch of a worker: its mode, its folders, the settings files with the hooks
        foreach (var name in new[] { "mcpServers", "allowedTools", "disallowedTools", "systemPrompt" })
        {
            options.Remove(name);
            worker.Remove(name);
        }

        Assert.Equal(worker.ToJsonString().Replace(plain, sid, StringComparison.Ordinal), options.ToJsonString());
        Assert.Equal("acceptEdits", JsonRead.Str(options["permissionMode"]));
        Assert.False(options.ContainsKey("settingSources"));
    }

    [Fact]
    public void The_instructions_are_only_the_text_of_the_launch()
    {
        foreach (var tool in new[] { CliCatalog.Claude, CliCatalog.Opencode, CliCatalog.Qwen, CliCatalog.Cursor, CliCatalog.Antigravity })
        {
            var (sid, launch) = Start(Fake(tool), AgentAccess.Write);
            var record = HostedSessions.Read(sid)!;

            Assert.Equal("Look for ideas.", JsonRead.Str(record["instructions"]));
            Assert.Null(record["agent"]);
            Assert.NotEqual("aiflow:worker", JsonRead.AsString(launch["agent"]));
        }
    }

    [Fact]
    public void Opencode_1_that_only_reads_runs_as_an_agent_that_denies_the_rest()
    {
        var (sid, launch) = Start(Fake(CliCatalog.Opencode), AgentAccess.Read);

        Assert.Equal(OpencodeCli.ReadAgent, JsonRead.Str(launch["agent"]));
        Assert.All(OpencodeCli.ReviewerVariables, v => Assert.Equal(v.Value, JsonRead.Str(launch["env"]![v.Key]))); // no config of the project
        Assert.False(launch.ContainsKey("wait_mcp"));
        var config = File(sid, "opencode.json");
        var (name, agent) = Assert.Single((JsonObject)config["agent"]!);
        Assert.Equal(OpencodeCli.ReadAgent, name);
        // the order counts: the last rule that fits wins
        Assert.Equal("""{"*":"deny","read":{"*":"allow","mcp:*":"deny"},"grep":"allow","glob":"allow","list":"allow","aiflow_run_*":"allow","external_directory":"deny"}""",
            agent!["permission"]!.ToJsonString());
        Assert.False(config.ContainsKey("permission"));
        var (serverName, server) = Assert.Single((JsonObject)config["mcp"]!);
        Assert.Equal(("aiflow_run", 125_000L), (serverName, JsonRead.Int(server!["timeout"])));
        Assert.True((bool)server["enabled"]!);
        Assert.Equal(["aiflow", "agent-mcp"], Texts(server["command"]));
        IsEnvironment(server["environment"]);
        Assert.Equal("""{"max_lines":100000,"max_bytes":400000}""", config["tool_output"]!.ToJsonString());
    }

    [Fact]
    public void Opencode_2_that_only_reads_has_the_same_rights_in_its_own_words()
    {
        var (sid, launch) = Start(Fake(CliCatalog.Opencode, "2.2.0"), AgentAccess.Read);

        Assert.Equal((OpencodeCli.ReadAgent, "aiflow_run"), (JsonRead.Str(launch["agent"]), JsonRead.Str(launch["wait_mcp"])));
        var config = File(sid, "opencode.json");
        Assert.Equal(["* * deny", "read * allow", "grep * allow", "glob * allow", "list * allow", "aiflow_run_* * allow", "external_directory * deny"],
            Rules(config["agents"]![OpencodeCli.ReadAgent]!["permissions"]));
        var (serverName, server) = Assert.Single((JsonObject)config["mcp"]!["servers"]!);
        Assert.Equal(("aiflow_run", 125_000L), (serverName, JsonRead.Int(server!["timeout"]!["execution"])));
        Assert.False((bool)server["disabled"]!);
        Assert.False((bool)server["codemode"]!);
        IsEnvironment(server["environment"]);
    }

    private static List<string> Rules(JsonNode? list) =>
        [.. ((JsonArray)list!).Select(r => $"{JsonRead.Str(r!["action"])} {JsonRead.Str(r["resource"])} {JsonRead.Str(r["effect"])}")];

    [Theory]
    [InlineData("1.19.5")]
    [InlineData("2.2.0")]
    public void Opencode_that_writes_has_the_server_of_the_run_and_not_the_board(string version)
    {
        var (sid, launch) = Start(Fake(CliCatalog.Opencode, version), AgentAccess.Write);

        Assert.Null(launch["agent"]);
        Assert.All(OpencodeCli.ReviewerVariables, v => Assert.False(((JsonObject)launch["env"]!).ContainsKey(v.Key)));
        var config = File(sid, "opencode.json");
        var v2 = version[0] == '2';
        Assert.Equal("aiflow_run", Assert.Single((JsonObject)(v2 ? config["mcp"]!["servers"] : config["mcp"])!).Key);
        List<string> rules = v2 ? Rules(config["permissions"])
            : [.. ((JsonObject)config["permission"]!).Where(p => p.Value is JsonValue).Select(p => $"{p.Key} * {JsonRead.Str(p.Value)}")];
        Assert.Contains("edit * allow", rules);
        Assert.Contains((v2 ? "shell" : "bash") + " * allow", rules);
        Assert.Contains("aiflow_run_* * allow", rules);
        Assert.Contains("aiflow_aiflow_* * deny", rules);
    }

    [Fact]
    public void Codex_that_writes_gets_the_server_and_the_board_is_off()
    {
        var fake = new FakeCodex(_root);
        var (sid, output) = fake.Cli.Launch(Spec(AgentAccess.Write));

        Assert.True(sid is not null, output);
        var config = (JsonObject)fake.Turns.Last()["launch"]!["codex"]!["thread"]!["config"]!;
        Assert.False((bool)config["mcp_servers.aiflow.enabled"]!);
        Assert.Equal(("aiflow", 125L, "approve"), (JsonRead.Str(config["mcp_servers.aiflow_run.command"]),
            JsonRead.Int(config["mcp_servers.aiflow_run.tool_timeout_sec"]), JsonRead.Str(config["mcp_servers.aiflow_run.default_tools_approval_mode"])));
        Assert.Equal(["agent-mcp"], Texts(config["mcp_servers.aiflow_run.args"]));
        IsEnvironment(config["mcp_servers.aiflow_run.env"]);
        Assert.True(config.ContainsKey("hooks"));
    }

    [Theory]
    [InlineData(CliCatalog.Qwen)]
    [InlineData(CliCatalog.Antigravity)]
    [InlineData(CliCatalog.Cursor)]
    public void The_other_clis_get_the_server_through_the_protocol(string tool)
    {
        var fake = Fake(tool);
        var (sid, launch) = Start(fake, AgentAccess.Write);

        var server = Assert.Single((JsonArray)launch["mcp_servers"]!)!;
        Assert.Equal(("aiflow_run", "aiflow"), (JsonRead.Str(server["name"]), JsonRead.Str(server["command"])));
        Assert.Equal(["agent-mcp"], Texts(server["args"]));
        IsEnvironment(new JsonObject(((JsonArray)server["env"]!).Select(e => KeyValuePair.Create(JsonRead.Str(e!["name"]), (JsonNode?)JsonRead.Str(e["value"])))));

        // the secret is not in the working copy, and no config names the server `aiflow`
        Assert.All(Directory.GetFiles(_root, "*", SearchOption.AllDirectories), f => Assert.DoesNotContain(Secret, System.IO.File.ReadAllText(f), StringComparison.Ordinal));
        switch (tool)
        {
            case CliCatalog.Qwen:
                var settings = File(sid, "settings.json");
                Assert.Equal(["mcp__aiflow_run"], Texts(settings["permissions"]!["allow"]));
                Assert.False(settings.ContainsKey("mcpServers"));
                Assert.True(settings.ContainsKey("hooks"));
                break;
            case CliCatalog.Antigravity:
                Assert.False(System.IO.File.Exists(Path.Combine(_root, ".agents", "mcp_config.json")));
                Assert.False(Directory.Exists(Path.Combine(_root, ".agents", "plugins", LspMcp.WorkspacePlugin)));
                Assert.True(System.IO.File.Exists(Path.Combine(_root, ".agents", "hooks.json")));
                break;
            default:
                Assert.Contains("Mcp(aiflow_run:*)", ((CursorCli)fake.Cli).Rules(HostedSessions.Read(sid)!));
                break;
        }
    }

    [Theory]
    [InlineData(CliCatalog.Qwen, AgentAccess.Read)]
    [InlineData(CliCatalog.Antigravity, AgentAccess.Read)]
    [InlineData(CliCatalog.Cursor, AgentAccess.Read)]
    [InlineData("custom-mycli", AgentAccess.Read)]
    [InlineData("custom-mycli", AgentAccess.Write)]
    [InlineData(CliCatalog.Claude, "admin")]
    public void A_cli_that_cannot_keep_the_level_is_refused_before_anything_starts(string tool, string access)
    {
        var fake = Fake(tool);

        var (sid, output) = fake.Cli.Launch(Spec(access));

        Assert.Null(sid);
        Assert.Equal(AgentAccess.Refusal(tool, access), output);
        Assert.Empty(fake.Turns);
        Assert.Empty(HostedSessions.All());
    }

    [Fact]
    public void Codex_that_only_reads_is_refused()
    {
        var fake = new FakeCodex(_root);

        Assert.Equal((null, AgentAccess.Refusal(CliCatalog.Codex, AgentAccess.Read)!), fake.Cli.Launch(Spec(AgentAccess.Read)));
        Assert.Empty(fake.Turns);
    }

    // what a start gives the CLI for the rights: all but the model
    private static string Rights(FakeAgentCli fake, string sid)
    {
        var launch = (JsonObject)fake.Turns.Last(t => t!["launch"] is not null)["launch"]!.DeepClone();
        launch.Remove("model");
        launch.Remove("variant");
        launch.Remove("effort");
        (launch["claude"] as JsonObject)?.Remove("model");
        (launch["claude"] as JsonObject)?.Remove("effort");
        (launch["claude"] as JsonObject)?.Remove("resume");
        (launch["env"] as JsonObject)?.Remove(CoAuthor.EnvVariable);
        return launch.ToJsonString().Replace("\"-m\",\"other/model\",", string.Empty, StringComparison.Ordinal) + (fake.Tool == CliCatalog.Opencode ? File(sid, "opencode.json").ToJsonString() : string.Empty);
    }

    [Theory]
    [InlineData(CliCatalog.Claude, AgentAccess.Read)]
    [InlineData(CliCatalog.Claude, AgentAccess.Write)]
    [InlineData(CliCatalog.Opencode, AgentAccess.Read)]
    [InlineData(CliCatalog.Opencode, AgentAccess.Write)]
    [InlineData(CliCatalog.Qwen, AgentAccess.Write)]
    public void Every_later_start_has_the_same_rights_and_server(string tool, string access)
    {
        var fake = Fake(tool); // its holder closes after each turn: each message below is a new start
        var (sid, _) = Start(fake, access);
        var before = Rights(fake, sid);
        var starts = fake.Turns.Count;

        void Same(string step)
        {
            Assert.True(fake.Turns.Count == ++starts, step);
            Assert.True(before == Rights(fake, sid), $"{step}\n{before}\n{Rights(fake, sid)}");
        }

        var wake = new LaunchSpec { Mode = "bypassPermissions", Dirs = ["C:/more"], Agent = "aiflow:planner" };
        Assert.Equal(sid, fake.Cli.Resume(sid, "go on", wake).Sid);
        Same("a wake with other settings");
        Assert.Equal(sid, fake.Cli.Resume(sid, "go on", wake with { Run = Run(access) }).Sid);
        Same("a wake that names the run");
        ((HolderCli)fake.Cli).Send(sid, "and this", "panel");
        Same("a message of the panel");
        ((HolderCli)fake.Cli).Model(sid, tool == CliCatalog.Claude ? "opus" : "other/model", string.Empty, "session");
        ((HolderCli)fake.Cli).Send(sid, "with another model", "panel");
        Same("another model");
    }

    [Fact]
    public void A_resume_with_another_level_or_run_or_of_a_session_without_one_is_refused()
    {
        foreach (var tool in new[] { CliCatalog.Claude, CliCatalog.Opencode })
        {
            var fake = Fake(tool);
            var (sid, _) = Start(fake, AgentAccess.Read);
            var (plain, output) = fake.Cli.Launch(new LaunchSpec { Name = "worker: a", Prompt = "do it" });
            Assert.True(plain is not null, output);
            var starts = fake.Turns.Count;

            Assert.Null(fake.Cli.Resume(sid, "go on", Spec(AgentAccess.Write)).Sid);
            Assert.Null(fake.Cli.Resume(sid, "go on", new LaunchSpec { Run = Run(AgentAccess.Read, "fence") }).Sid);
            Assert.Null(fake.Cli.Resume(plain!, "go on", Spec(AgentAccess.Read)).Sid);

            // the record is gone, only the conversation is left
            var thread = JsonRead.Str(HostedSessions.Read(sid)!["thread_id"]);
            System.IO.File.Delete(HostedSessions.RecordPath(sid));
            Assert.Null(fake.Cli.Resume(thread, "go on", Spec(AgentAccess.Read)).Sid);
            Assert.Null(fake.Cli.Resume(sid, "go on", Spec(AgentAccess.Read)).Sid);
            Assert.Equal(starts, fake.Turns.Count);
        }
    }

    [Fact]
    public void A_damaged_run_block_starts_nothing()
    {
        var fake = Fake(CliCatalog.Claude);
        var (sid, _) = Start(fake, AgentAccess.Read);
        HostedSessions.Update(sid, r => r["run"]!["access"] = null);

        Assert.Null(fake.Cli.Resume(sid, "go on", new LaunchSpec()).Sid);
        Assert.Single(fake.Turns);
    }

    [Fact]
    public void The_chat_of_a_run_stays_with_its_cli()
    {
        var fake = Fake(CliCatalog.Claude);
        var (sid, _) = Start(fake, AgentAccess.Read);
        var plain = fake.Cli.Launch(new LaunchSpec { Name = "worker: a", Prompt = "do it" }).Sid!;
        var cli = (HolderCli)fake.Cli;

        Assert.NotNull(cli.BoundError(sid));
        Assert.Equal(cli.BoundError(sid), cli.LeaveError(sid));
        Assert.Null(cli.BoundError(plain));
        Assert.Null(cli.LeaveError(plain));
    }

    [Fact]
    public void A_session_of_a_built_in_role_has_nothing_of_a_run()
    {
        foreach (var tool in new[] { CliCatalog.Claude, CliCatalog.Opencode, CliCatalog.Qwen, CliCatalog.Cursor, CliCatalog.Antigravity })
        {
            var fake = Fake(tool, "2.2.0");
            var (sid, output) = fake.Cli.Launch(Spec(AgentAccess.Write) with { Run = null });
            Assert.True(sid is not null, output);
            var launch = (JsonObject)fake.Turns.Last()["launch"]!;

            Assert.False(HostedSessions.Read(sid!)!.ContainsKey("run"));
            Assert.DoesNotContain("aiflow_run", launch.ToJsonString(), StringComparison.Ordinal);
            Assert.All(["mcp_servers", "wait_mcp"], name => Assert.False(launch.ContainsKey(name)));
            Assert.All(["mcpServers", "tools", "allowedTools", "disallowedTools"], name => Assert.False((launch["claude"] as JsonObject)?.ContainsKey(name) ?? false));
            if (tool == CliCatalog.Opencode)
            {
                var config = File(sid!, "opencode.json");
                Assert.Equal("aiflow", Assert.Single((JsonObject)config["mcp"]!["servers"]!).Key);
                Assert.False(config.ContainsKey("tool_output"));
            }
        }
    }

    [Fact]
    public void The_secret_is_not_in_the_text_of_a_run() => Assert.DoesNotContain(Secret, $"{Spec(AgentAccess.Read)}", StringComparison.Ordinal);
}
