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

    private readonly CliRegistry _savedRegistry;

    public RunSessionTests()
    {
        _savedRegistry = CliRegistry.Current;
        CliRegistry.Current = TestCliPlugins.DefaultRegistry();
        _root = Path.Combine(_env.Dir, "repo");
        Directory.CreateDirectory(_root);
        _env.Trust(_root);
    }

    public void Dispose()
    {
        CliRegistry.Current = _savedRegistry;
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
    public void The_instructions_are_only_the_text_of_the_launch()
    {
        foreach (var tool in new[] { "claude", "opencode" })
        {
            var (sid, launch) = Start(Fake(tool), AgentAccess.Write);
            var record = HostedSessions.Read(sid)!;

            Assert.Equal("Look for ideas.", JsonRead.Str(record["instructions"]));
            Assert.Null(record["agent"]);
            Assert.NotEqual("aiflow:worker", JsonRead.AsString(launch["agent"]));
        }
    }

    [Theory]
    [InlineData("custom-mycli", AgentAccess.Read)]
    [InlineData("custom-mycli", AgentAccess.Write)]
    [InlineData("claude", "admin")]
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

        Assert.Equal((null, AgentAccess.Refusal("codex", AgentAccess.Read)!), fake.Cli.Launch(Spec(AgentAccess.Read)));
        Assert.Empty(fake.Turns);
    }

    // what a start gives the CLI for the rights: all but the model
    private static string Rights(FakeAgentCli fake, string sid)
    {
        var launch = (JsonObject)fake.Turns.Last(t => t!["launch"] is not null)["launch"]!.DeepClone();
        launch.Remove("model");
        launch.Remove("variant");
        launch.Remove("effort");
        (launch["env"] as JsonObject)?.Remove(CoAuthor.EnvVariable);
        return launch.ToJsonString();
    }

    [Theory]
    [InlineData("claude", AgentAccess.Read)]
    [InlineData("claude", AgentAccess.Write)]
    [InlineData("opencode", AgentAccess.Read)]
    [InlineData("opencode", AgentAccess.Write)]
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
        ((HolderCli)fake.Cli).Model(sid, tool == "claude" ? "opus" : "other/model", string.Empty, "session");
        ((HolderCli)fake.Cli).Send(sid, "with another model", "panel");
        Same("another model");
    }

    [Fact]
    public void A_resume_with_another_level_or_run_or_of_a_session_without_one_is_refused()
    {
        foreach (var tool in new[] { "claude", "opencode" })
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
        var fake = Fake("claude");
        var (sid, _) = Start(fake, AgentAccess.Read);
        HostedSessions.Update(sid, r => r["run"]!["access"] = null);

        Assert.Null(fake.Cli.Resume(sid, "go on", new LaunchSpec()).Sid);
        Assert.Single(fake.Turns);
    }

    [Fact]
    public void The_chat_of_a_run_stays_with_its_cli()
    {
        var fake = Fake("claude");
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
        foreach (var tool in new[] { "claude", "opencode" })
        {
            var fake = Fake(tool, "2.2.0");
            var (sid, output) = fake.Cli.Launch(Spec(AgentAccess.Write) with { Run = null });
            Assert.True(sid is not null, output);
            var launch = (JsonObject)fake.Turns.Last()["launch"]!;

            Assert.False(HostedSessions.Read(sid!)!.ContainsKey("run"));
            Assert.DoesNotContain("aiflow_run", launch.ToJsonString(), StringComparison.Ordinal);
            Assert.All(["mcp_servers", "wait_mcp"], name => Assert.False(launch.ContainsKey(name)));
        }
    }

    [Fact]
    public void The_secret_is_not_in_the_text_of_a_run() => Assert.DoesNotContain(Secret, $"{Spec(AgentAccess.Read)}", StringComparison.Ordinal);
}
