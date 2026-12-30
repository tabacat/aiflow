using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Server.Modes;
using Aiflow.Server.Tests.Nodes;
using Aiflow.Service.Actions;
using Aiflow.Service.Limits;
using Aiflow.Service.Node;
using Aiflow.Testing;

namespace Aiflow.Service.Tests.Node;

/// <summary>
/// The limits and the project groups of the computer as the server gets them, and its commands that change them. Three
/// projects: the one of the case, <c>shop</c>, and <c>private</c>, which is closed to the server.
/// </summary>
public sealed class ServerViewTests : PanelCase
{
    private const string Alice = "remote:alice";

    private readonly string _shop;
    private readonly string _private;

    public ServerViewTests()
    {
        _shop = Folder("shop", []);
        _private = Folder("private", new JsonObject { ["remote"] = false });
    }

    private string Folder(string name, JsonObject config)
    {
        var root = Path.Combine(Project.Tmp, name);
        Directory.CreateDirectory(Path.Combine(root, ".aiflow"));
        AiflowJson.Write(Path.Combine(root, ".aiflow", "config.json"), config);
        return root;
    }

    private string Shop => PanelLinks.ProjectKey(_shop);

    private string Private => PanelLinks.ProjectKey(_private);

    private LocalProjects Projects(params string[] more) => new(() => [Root, _shop, _private, .. more], Clock);

    private JsonObject Snapshot(JsonNode? limits = null)
    {
        var projects = Projects();
        return RemoteState.State(projects.Stores(), projects.ProjectState, 7, Clock, limits: limits);
    }

    private static void Group(string id, string name, params string[] keys)
    {
        var groups = GlobalSettings.ReadGroups().Append(new ProjectGroup(id, name, keys, false));
        AiflowJson.Write(GlobalSettings.ConfigPath(), new JsonObject { ["project_groups"] = ProjectGroups.ToJson(groups) });
    }

    /// <summary>A command of the server: the fields are in the value.</summary>
    private (int Status, JsonObject Body) Remote(string action, JsonObject value, LocalActions? actions = null, string? project = null) =>
        Run(action, new JsonObject { ["project"] = project ?? Key, ["value"] = value }, Alice,
            actions ?? PanelHost.ActionsOf(Projects(), null, null, Seams));

    private static string Keys(JsonNode? groups) =>
        string.Join(" | ", groups!.AsArray().Select(g => string.Join(" ", g!["keys"]!.AsArray().Select(k => (string)k!))));

    [Fact]
    public void Snapshot_with_limits_and_groups_is_valid_against_the_schema()
    {
        Group("g00000001", "Shop", Key, Shop);
        Aiflow.Core.CliTools.CliBridge.Current = new Aiflow.Testing.TestCliPlugins.FakeBridge((pluginId, method, _) =>
            method == "cli.limits" && pluginId is "cli-claude" or "cli-opencode"
                ? new JsonObject
                {
                    ["state"] = "ok",
                    ["windows"] = new JsonArray(new JsonObject
                    {
                        ["key"] = "week",
                        ["used_percent"] = 20,
                        ["resets_at"] = Time.Iso(Clock.Now.AddDays(2)),
                    }),
                }
                : new JsonObject { ["ok"] = true });
        Aiflow.Core.CliTools.CliRegistry.Current = new Aiflow.Core.CliTools.CliRegistry([
            Aiflow.Testing.TestCliPlugins.ClaudeDescriptor(),
            Aiflow.Testing.TestCliPlugins.OpencodeDescriptor(),
        ]);
        var host = new ServiceHost(Seams);
        host.Limits.Refresh();
        host.Limits.Tick();
        var limits = host.Limits.Limits();

        var snap = Snapshot(limits);

        ProtocolSchemas.AssertValid("state.request", snap.ToJsonString());
        Assert.Equal($"{Key} {Shop}", Keys(snap["project_groups"]));
        Assert.Equal(2, snap["limits"]!["providers"]!.AsArray().Count);
        Assert.NotNull(limits!["providers"]); // the snapshot has a copy
        Assert.False(snap.ContainsKey("app_plugins")); // the plugins of this computer are not for a server
    }

    [Fact]
    public void Snapshot_without_limits_and_groups_has_an_empty_list_and_no_limits()
    {
        var snap = Snapshot();

        Assert.Empty(snap["project_groups"]!.AsArray());
        Assert.False(snap.ContainsKey("limits"));
        ProtocolSchemas.AssertValid("state.request", snap.ToJsonString());
    }

    [Fact]
    public void The_result_of_a_run_of_a_plugin_agent_stays_on_this_computer()
    {
        Add("sort-ideas", new JsonObject { ["kind"] = TaskStates.AgentKind, ["state"] = "done" });
        var files = AgentRunFiles.Of(Store, "sort-ideas");
        files.Create(new AgentRun { Plugin = "acme-board", Agent = "sorter", Access = AgentAccess.Read, Format = AgentRun.PlainText }, "Sort.", null);
        files.Change(s =>
        {
            ((JsonArray)s["failed"]!).Add(new JsonObject { ["kind"] = "check", ["reason"] = "the refusal of the board" });
            return s["accepted"] = files.WriteResult(AgentRun.PlainText, "the order of the ideas"u8.ToArray(), "t");
        });

        var text = AiflowJson.Line(Snapshot());

        Assert.Contains("sort-ideas", text, StringComparison.Ordinal);
        Assert.DoesNotContain("the order of the ideas", text, StringComparison.Ordinal);
        Assert.DoesNotContain("the refusal of the board", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Closed_project_does_not_get_out_through_a_group()
    {
        Group("g00000001", "Three", Key, Private, Shop);
        Assert.Equal($"{Key} {Shop}", Keys(Snapshot()["project_groups"]));

        AiflowJson.Write(GlobalSettings.ConfigPath(), new JsonObject());
        Group("g00000002", "Secret pair", Key, Private);
        var text = AiflowJson.Line(Snapshot());

        Assert.DoesNotContain(Private, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret pair", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Failing_limits_do_not_stop_the_snapshot()
    {
        var projects = Projects();
        var client = new NodeClient(projects.Stores, (_, _) => (200, []), projects.ProjectState, Clock, LogText.WriteLine,
            limits: () => throw new InvalidOperationException("raw text"));

        Assert.False(client.Snapshot().ContainsKey("limits"));
        Assert.DoesNotContain("raw text", LogText.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void User_of_the_server_joins_renames_collapses_and_leaves()
    {
        var (status, joined) = Remote("project_groups", new JsonObject { ["op"] = "join", ["key"] = Key, ["target"] = Shop });
        Assert.Equal((200, $"{Shop} {Key}"), (status, Keys(joined["project_groups"])));
        var id = (string)joined["project_groups"]![0]!["id"]!;

        Assert.Equal(200, Remote("project_groups", new JsonObject { ["op"] = "rename", ["id"] = id, ["value"] = "Storefront" }).Status);
        Assert.Equal(200, Remote("project_groups", new JsonObject { ["op"] = "collapse", ["id"] = id, ["value"] = true }).Status);
        var group = Assert.Single(GlobalSettings.ReadGroups());
        Assert.Equal(("Storefront", true), (group.Name, group.Collapsed));

        Assert.Equal(200, Remote("project_groups", new JsonObject { ["op"] = "leave", ["key"] = Key }).Status);
        Assert.Empty(GlobalSettings.ReadGroups());
    }

    [Fact]
    public void User_of_the_server_does_not_reach_a_closed_project_or_its_group()
    {
        Group("g00000001", "Secret pair", Private, Key);
        JsonObject[] refused =
        [
            new() { ["op"] = "join", ["key"] = Shop, ["target"] = Private },
            new() { ["op"] = "join", ["key"] = Private, ["target"] = Shop },
            new() { ["op"] = "leave", ["key"] = Private },
            new() { ["op"] = "join", ["key"] = Shop, ["target"] = "g00000001" },
            // the open project of the hidden pair: the server shows it without a group
            new() { ["op"] = "join", ["key"] = Key, ["target"] = Shop },
            new() { ["op"] = "join", ["key"] = Shop, ["target"] = Key },
            new() { ["op"] = "leave", ["key"] = Key },
            new() { ["op"] = "rename", ["id"] = "g00000001", ["value"] = "x" },
            new() { ["op"] = "collapse", ["id"] = "g00000001", ["value"] = true },
        ];

        foreach (var value in refused)
        {
            var (status, body) = Remote("project_groups", value);
            Assert.Equal(400, status);
            Assert.DoesNotContain("Secret", body.ToJsonString(), StringComparison.Ordinal);
            Assert.DoesNotContain(Private, body.ToJsonString(), StringComparison.Ordinal);
        }

        var group = Assert.Single(GlobalSettings.ReadGroups());
        Assert.Equal(("Secret pair", false), (group.Name, group.Collapsed));
        Assert.Equal([Private, Key], group.Keys);

        // the same rename in the local panel
        var local = Run("project_groups", new JsonObject { ["op"] = "rename", ["id"] = "g00000001", ["value"] = "Mine" },
            actions: PanelHost.ActionsOf(Projects(), null, null, Seams));
        Assert.Equal(200, local.Status);
    }

    [Fact]
    public void Answer_to_the_server_has_the_groups_of_the_snapshot_only()
    {
        Group("g00000001", "Three", Key, Private, Shop);

        var (_, body) = Remote("project_groups", new JsonObject { ["op"] = "collapse", ["id"] = "g00000001", ["value"] = true });

        Assert.Equal($"{Key} {Shop}", Keys(body["project_groups"]));
        Assert.Contains(Private, Assert.Single(GlobalSettings.ReadGroups()).Keys);
    }

    [Fact]
    public void Project_of_the_command_must_be_open_but_not_set_up()
    {
        var plain = Path.Combine(Project.Tmp, "plain");
        Directory.CreateDirectory(plain);
        var actions = PanelHost.ActionsOf(Projects(plain), null, null, Seams);
        var join = new JsonObject { ["op"] = "join", ["key"] = Key, ["target"] = PanelLinks.ProjectKey(plain) };

        Assert.Equal(404, Remote("project_groups", (JsonObject)join.DeepClone(), actions, Private).Status);
        Assert.Equal(404, Remote("project_groups", (JsonObject)join.DeepClone(), actions, "0123456789").Status);
        Assert.Equal(200, Remote("project_groups", join, actions, PanelLinks.ProjectKey(plain)).Status);
        Assert.Equal(404, Run("tick", new JsonObject { ["project"] = PanelLinks.ProjectKey(plain) }, Alice, actions).Status);
    }

    [Fact]
    public void Permission_of_a_user_of_the_server_lifts_the_hold()
    {
        Hold();
        var service = PanelHost.ActionsOf(Projects(), new ServiceHost(Seams), () => { }, Seams);

        Assert.Equal(400, Remote("allow_limit", new JsonObject { ["provider"] = "claude", ["windows"] = new JsonArray() }, service).Status);
        var (status, body) = Remote("allow_limit", new JsonObject { ["provider"] = "claude", ["windows"] = new JsonArray("week") }, service);

        Assert.Equal(200, status);
        Assert.Empty(body["limits"]!["holds"]!.AsArray());
        Assert.Empty(LimitHolds.Read());
    }

    private void ConfigureHold()
    {
        Aiflow.Core.CliTools.CliBridge.Current = new Aiflow.Testing.TestCliPlugins.FakeBridge((pluginId, method, _) =>
            method == "cli.limits" && pluginId == "cli-claude"
                ? new JsonObject
                {
                    ["state"] = "ok",
                    ["windows"] = new JsonArray(new JsonObject
                    {
                        ["key"] = "week",
                        ["used_percent"] = 85,
                        ["resets_at"] = Time.Iso(Clock.Now.AddDays(2)),
                    }),
                }
                : new JsonObject { ["ok"] = true });
        Aiflow.Core.CliTools.CliRegistry.Current = Aiflow.Testing.TestCliPlugins.DefaultRegistry();
        Assert.Null(GlobalSettings.SetApproval("claude", "week", 80));
    }

    private void Hold()
    {
        ConfigureHold();
        var limits = new ServiceHost(Seams).Limits;
        limits.Refresh();
        limits.Tick();
        Assert.Single(LimitHolds.Read());
    }

    /// <summary>The service serves no project, so there is no queue pass: every poke is of the change itself.</summary>
    [Fact]
    public void Groups_a_permission_and_a_hold_are_sent_at_once_without_a_queue_pass()
    {
        // Keep the background Serve() loop from starting an async cli.limits fetch with the default bridge
        // before ConfigureHold() swaps it in (otherwise Refresh() skips the plugin while that fetch is in flight).
        Aiflow.Core.CliTools.CliRegistry.Current = Aiflow.Core.CliTools.CliRegistry.Empty;
        AiflowJson.Write(GlobalSettings.ConfigPath(), new JsonObject { ["ui_port"] = 0 });
        var node = new CountingNode();
        var ready = new ManualResetEventSlim();
        var host = new ServiceHost(Seams with
        {
            StartNode = _ =>
            {
                ready.Set();
                return node;
            },
        });
        var serve = new Thread(() => host.Serve()) { IsBackground = true };
        serve.Start();
        Assert.True(ready.Wait(TimeSpan.FromSeconds(20)));
        var actions = PanelHost.ActionsOf(Projects(), host, () => { }, Seams);

        void Sent(string change, Action act)
        {
            var before = node.Pokes;
            act();
            Assert.True(NodeServerStub.WaitFor(() => node.Pokes > before, TimeSpan.FromSeconds(10)), change);
        }

        try
        {
            Sent("local group", () => Run("project_groups", new JsonObject { ["op"] = "join", ["key"] = Key, ["target"] = Shop }, actions: actions));
            Sent("remote group", () => Remote("project_groups", new JsonObject { ["op"] = "leave", ["key"] = Key }, actions));
            Assert.Equal(400, Remote("project_groups", new JsonObject { ["op"] = "dance" }, actions).Status);
            Assert.Equal(2, node.Pokes); // from here on the loop of the service can tell the same hold a second time
            Sent("hold", () =>
            {
                ConfigureHold();
                Assert.True(NodeServerStub.WaitFor(() => ((JsonArray)host.Limits.Refresh()["providers"]!).Count > 0, TimeSpan.FromSeconds(10)), "limits");
                host.Limits.Tick();
            });
            Assert.Single(LimitHolds.Read());
            Sent("permission", () => Remote("allow_limit", new JsonObject { ["provider"] = "claude", ["windows"] = new JsonArray("week") }, actions));
        }
        finally
        {
            host.RequestStop();
            Assert.True(serve.Join(TimeSpan.FromSeconds(20)));
        }
    }

    [Fact]
    public void Only_the_start_and_the_end_of_a_hold_are_told()
    {
        var told = 0;
        var monitor = new LimitsMonitor(Seams, Home, () => [], _ => { }, () => null, work => work(), LogText.WriteLine, () => told++);
        Hold();
        LimitHolds.Drop("claude", Home); // the hold of the helper; the monitor starts its own

        monitor.Tick();
        Assert.Equal(1, told);
        monitor.Tick(); // the same use again
        Assert.Equal(1, told);

        monitor.Allow("claude", ["week"]);
        Assert.Equal(2, told);
        monitor.Allow("claude", ["week"]); // nothing is held any more
        monitor.Tick();
        Assert.Equal(2, told);
    }

    private sealed class CountingNode : INodeClient
    {
        private int _pokes;

        public int Pokes => Volatile.Read(ref _pokes);

        public void Poke() => Interlocked.Increment(ref _pokes);

        public void ChatsChanged()
        {
        }

        public void Joined()
        {
        }

        public void Close(TimeSpan wait)
        {
        }
    }
}
