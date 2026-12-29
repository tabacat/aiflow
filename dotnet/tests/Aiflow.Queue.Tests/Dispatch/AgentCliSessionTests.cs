using System.Text.Json.Nodes;
using Aiflow.Core.CliTools;
using Aiflow.Queue.Dispatch;
using Aiflow.Tools.Sessions;

namespace Aiflow.Queue.Tests.Dispatch;

/// <summary>
/// The session roles on holder-backed CLIs and generic plugin SearchGuard metadata sync.
/// </summary>
public sealed class AgentCliSessionTests : ProjectCase
{
    public AgentCliSessionTests()
    {
        Opencode = new FakeAgentCli(CliCatalog.Opencode, Store.Root) { RunTurns = false };
    }

    private FakeAgentCli Opencode { get; }

    protected override SessionClis Clis => new([Claude, Opencode.Cli]);

    private JsonObject Entry(string tid, string role) => (JsonObject)((JsonArray)Task(tid)["sessions"]![role]!)[^1]!;

    [Fact]
    public void An_amendment_to_a_working_opencode_session_goes_into_it_at_once_and_one_time()
    {
        var opencode = new FakeAgentCli(CliCatalog.Opencode, Store.Root) { RunTurns = false, KeepHolder = true };
        var dispatcher = new Dispatcher(Store, new SessionClis([Claude, opencode.Cli]), Gh, Spawners,
            mergeInspect: (_, _) => new MergeCheck("wait", string.Empty, 0, true));
        SetConfig(new JsonObject { ["worker_tool"] = "opencode" });
        Add("live", new JsonObject { ["kind"] = "session" });
        dispatcher.Tick();
        var sid = JsonRead.Str(Entry("live", "worker")["id"]);
        Assert.Equal(HostedSessions.Running, JsonRead.AsString(HostedSessions.Read(sid)!["status"])); // its turn runs

        Patch("live", new JsonObject
        {
            ["amendments"] = new JsonArray(new JsonObject { ["n"] = 1, ["text"] = "ещё", ["at"] = Ago(0), ["source"] = "cli" }),
        });
        dispatcher.Tick();
        dispatcher.Tick();

        var sent = Assert.Single(opencode.Channel);
        Assert.Equal(("send", "queue"), (JsonRead.Str(sent["cmd"]), JsonRead.Str(sent["source"])));
        Assert.Contains("ещё", JsonRead.Str(sent["text"]));
        Assert.Single(opencode.Turns, t => t["launch"] is not null); // no second holder
        Assert.Equal($"aiflow session-events {sid} --chat", dispatcher.OpenHint(Entry("live", "worker")));
    }

    [Fact]
    public void A_session_role_saved_on_gemini_fails_with_the_cause_and_launches_nothing()
    {
        SetConfig(new JsonObject { ["planner_tool"] = "gemini" });
        Add("a");
        Tick();

        Assert.Empty(Claude.Launched);
        Assert.Empty(Opencode.Turns);
    }

    [Fact]
    public void SyncSearchGuard_writes_generic_plugin_hook_guard_metadata_and_cleans_up_reads()
    {
        var prevRegistry = CliRegistry.Current;
        try
        {
            var descriptor = new CliDescriptor(
                "cli-guarded",
                "1.0.0",
                Env.Dir,
                "CliGuarded.dll",
                Enabled: true,
                CliId: "opencode",
                NameText: new CliText("Guarded", "Guarded"),
                Abbr: "Gd",
                DefaultOn: false,
                InstallHintText: null,
                SessionHintText: null,
                Capabilities: new CliCapabilities(true, false, "none", true, false, false, false, 200_000, ["write"], [], [], null),
                CoAuthor: null,
                Preamble: null,
                PreamblePath: null,
                Hooks: new CliHooks(
                    ["search-guard"],
                    PluginFlag: true,
                    SearchGuard: true,
                    SubagentGuardBypass: true,
                    ReadGuard: new CliReadGuard(4, 7, "custom {path} {count}/{budget}"),
                    SearchGuardReason: "custom {found} {mark}"),
                Harnesses: [],
                Limits: null);
            CliRegistry.Current = new CliRegistry([descriptor]);

            SetConfig(new JsonObject { ["worker_tool"] = "opencode", ["search_guard"] = "deny" });
            Add("live", new JsonObject { ["kind"] = "session" });
            Tick();
            var sid = JsonRead.Str(Entry("live", "worker")["id"]);
            HostedSessions.Update(sid, r => r["thread_id"] = "thread-42");
            Tick();

            var guardDir = Path.Combine(AiflowPaths.Home(), "guard");
            var guardPath = Path.Combine(guardDir, $"{sid}.json");
            var readsPath = Path.Combine(guardDir, $"{sid}.reads.json");
            var guard = (JsonObject)AiflowJson.Read(guardPath)!;
            Assert.Equal("deny", JsonRead.Str(guard["mode"]));
            Assert.Equal("opencode", JsonRead.Str(guard["cli"]));
            Assert.True(JsonRead.Truthy(guard["subagent_guard_bypass"]));
            Assert.Equal("thread-42", JsonRead.Str(guard["thread_id"]));
            Assert.Equal(4, JsonRead.Int(guard["read_guard"]!["default_budget"]));
            Assert.Equal(7, JsonRead.Int(guard["read_guard"]!["worker_budget"]));
            Assert.Equal("custom {path} {count}/{budget}", JsonRead.Str(guard["read_guard"]!["reason_template"]));
            Assert.Equal("custom {found} {mark}", JsonRead.Str(guard["search_guard_reason"]));

            AiflowJson.Write(readsPath, new JsonObject { ["allowed"] = new JsonArray("src/A.cs"), ["warned"] = new JsonArray() });
            Patch("live", new JsonObject { ["state"] = "done" });
            Tick();

            Assert.False(File.Exists(guardPath));
            Assert.False(File.Exists(readsPath));
        }
        finally
        {
            CliRegistry.Current = prevRegistry;
        }
    }
}
