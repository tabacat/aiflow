using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.PluginHost;
using Aiflow.PluginHost.Tests;
using Aiflow.Server.Modes;
using Aiflow.Service.Plugins;

namespace Aiflow.Service.Tests;

/// <summary>The app plugins through the actions of the panel. The program of the processes does not exist: a start fails at once.</summary>
public sealed class AppPluginActionsTests : PanelCase
{
    private static readonly PluginRights Rights = new(new PluginRight("secrets", "Aiflow.Plugin.Secrets"),
        new PluginRight("rules", "Aiflow.Plugin.Rules", Critical: true), new PluginRight("tasks.create", "Aiflow.Plugin.Tasks.Create"),
        new PluginRight("events", "Aiflow.Plugin.Events"), new PluginRight("agents", "Aiflow.Plugin.Agents"),
        new PluginRight("agents.shared", "Aiflow.Plugin.Agents.Shared"));

    private readonly List<ServiceHost> _hosts = [];
    private readonly FakeWeb _web = new();
    private readonly ManualResetEventSlim _gh = new(true); // closed: gh hangs
    private readonly LocalActions _actions;

    public AppPluginActionsTests()
        : base("en")
    {
        Seams = Seams with
        {
            PluginTimes = new PluginTimes { Restarts = [] },
            PluginRights = Rights,
            PluginHttp = () => _web,
            Run = (cmd, _, _, _) =>
            {
                _gh.Wait();
                return _repo is { } bytes ? new ProcessResult(cmd, 0, string.Empty, string.Empty) { StdoutBytes = bytes }
                    : new ProcessResult(cmd, 1, string.Empty, "gh: Not Found (HTTP 404)");
            },
        };
        _actions = Service();
    }

    private byte[]? _repo;

    private string Source => Path.Combine(Project.Tmp, "dev");

    private string StoreFile => Path.Combine(Home, "app-plugins", "plugins.json");

    public override void Dispose()
    {
        _gh.Set();
        foreach (var host in _hosts)
        {
            host.Plugins.Dispose();
        }

        base.Dispose();
    }

    private LocalActions Service()
    {
        var host = new ServiceHost(Seams);
        _hosts.Add(host);
        return PanelHost.ActionsOf(new LocalProjects(() => [Root], Clock), host, () => { }, Seams);
    }

    private JsonObject Ok(string action, JsonObject? body = null, LocalActions? actions = null)
    {
        var (status, answer) = Run(action, body, actions: actions ?? _actions);
        Assert.True(status == 200, answer.ToJsonString());
        return answer;
    }

    private string Refused(string action, JsonObject? body = null)
    {
        var (status, answer) = Run(action, body, actions: _actions);
        Assert.Equal(400, status);
        return (string)answer["error"]!;
    }

    private void WriteSource(string version, params string[] rights)
    {
        Packages.Emit(Source, "Acme");
        AiflowJson.Write(Path.Combine(Source, "plugin.json"), new JsonObject
        {
            ["id"] = "acme",
            ["version"] = version,
            ["api"] = "1.0",
            ["entry"] = "Acme.dll",
            ["rights"] = new JsonArray([.. rights.Select(r => (JsonNode)r)]),
        });
    }

    private JsonObject Prepare() => (JsonObject)Ok("prepare_app_plugin", new JsonObject { ["id"] = "acme", ["source"] = Source })["package"]!;

    private static JsonObject InstallOf(JsonObject package, params string[] critical) => new()
    {
        ["token"] = (string?)package["token"],
        ["critical"] = new JsonArray([.. critical.Select(r => (JsonNode)r)]),
    };

    private static JsonObject Row(JsonObject list) => (JsonObject)Assert.Single((JsonArray)list["plugins"]!)!;

    private static List<string?> Texts(JsonNode? list) => [.. list!.AsArray().Select(i => (string?)i)];

    [Fact]
    public void Sources_are_added_checked_and_removed()
    {
        Assert.Empty((JsonArray)Ok("get_app_plugins")["sources"]!);
        Assert.Contains("index.json", Refused("add_app_plugin_source", new JsonObject { ["value"] = Project.Tmp }), StringComparison.Ordinal);
        Assert.Empty((JsonArray)Ok("get_app_plugins")["sources"]!);

        WriteSource("1.0.0");
        var list = Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        var source = Assert.Single((JsonArray)list["sources"]!)!;
        Assert.Equal((Source, "folder", 1), ((string?)source["address"], (string?)source["kind"], (int?)source["count"]));
        Assert.Equal("acme", (string?)Assert.Single((JsonArray)list["offered"]!)!["id"]);
        Refused("add_app_plugin_source", new JsonObject { ["value"] = Source });

        Directory.Delete(Source, recursive: true);
        source = Assert.Single((JsonArray)Ok("refresh_app_plugins")["sources"]!)!;
        Assert.Contains("index.json", (string?)source["error"], StringComparison.Ordinal);

        Assert.Empty((JsonArray)Ok("remove_app_plugin_source", new JsonObject { ["value"] = Source })["sources"]!);
    }

    private static byte[] Catalog(string version) => Encoding.UTF8.GetBytes(
        $$"""{"schema":1,"plugins":[{"id":"acme","versions":[{"version":"{{version}}","api":"1.0","file":"a.zip","sha256":"{{new string('0', 64)}}"}]}]}""");

    [Theory]
    [InlineData("https://acme.example/index.json", "url", "404")]
    [InlineData("github:acme/plugins", "github", "gh auth login")]
    public void Sources_of_the_network_are_added_refreshed_and_removed(string address, string kind, string failure)
    {
        void Publish(byte[]? catalog)
        {
            _repo = catalog;
            _web.Pages.Remove("https://acme.example/index.json");
            if (catalog is not null)
            {
                _web.Pages["https://acme.example/index.json"] = catalog;
            }
        }

        JsonObject Only(JsonObject list) => (JsonObject)Assert.Single((JsonArray)list["sources"]!)!;
        var body = new JsonObject { ["value"] = address };

        Assert.Contains(failure, Refused("add_app_plugin_source", (JsonObject)body.DeepClone()), StringComparison.Ordinal);
        Publish(Catalog("1.0.0"));
        var list = Ok("add_app_plugin_source", (JsonObject)body.DeepClone());
        Assert.Equal((address, kind, 1), ((string?)Only(list)["address"], (string?)Only(list)["kind"], (int?)Only(list)["count"]));

        Publish(Catalog("1.1.0"));
        Assert.Equal("1.1.0", (string?)Assert.Single((JsonArray)Ok("refresh_app_plugins")["offered"]!)!["version"]);

        Publish(null);
        list = Ok("refresh_app_plugins");
        Assert.Contains(failure, (string?)Only(list)["error"], StringComparison.Ordinal);
        Assert.Empty((JsonArray)list["offered"]!);

        Assert.Empty((JsonArray)Ok("remove_app_plugin_source", body)["sources"]!);
    }

    [Fact]
    public async Task A_source_that_hangs_holds_up_no_change()
    {
        WriteSource("1.0.0");
        Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        _repo = Catalog("1.0.0");
        Ok("add_app_plugin_source", new JsonObject { ["value"] = "github:acme/plugins" });
        Ok("install_app_plugin", InstallOf(Prepare()));

        _gh.Reset();
        var refresh = Task.Run(() => _hosts[0].Plugins.RefreshNow());
        var watch = Stopwatch.StartNew();
        Ok("enable_app_plugin", new JsonObject { ["id"] = "acme", ["enabled"] = false });
        Ok("get_app_plugins"); // every source was read once

        var next = Service(); // the first reading of a new service
        var list = Ok("enable_app_plugin", new JsonObject { ["id"] = "acme", ["enabled"] = false }, next);
        Assert.True((bool?)list["sources"]![1]!["reading"]);
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));

        _gh.Set();
        await refresh;
        Assert.Null(Ok("get_app_plugins", actions: next)["sources"]![1]!["reading"]);
    }

    [Fact]
    public void The_texts_follow_the_language_of_aiflow_without_an_install()
    {
        WriteSource("1.0.0", "secrets");
        var file = Path.Combine(Source, "plugin.json");
        var manifest = AiflowJson.Read(file)!;
        manifest["name"] = new JsonObject { ["en"] = "Board", ["ru"] = "Доска" };
        manifest["description"] = new JsonObject { ["en"] = "Ideas", ["ru"] = "Идеи" };
        AiflowJson.Write(file, manifest);
        var list = Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });

        static void Speak(string language)
        {
            Environment.SetEnvironmentVariable("AIFLOW_LANG", language); // the case puts the old one back
            Lang.Forget();
        }

        static (string?, string?) Both(JsonNode one) => ((string?)one["name"], (string?)one["description"]);
        JsonNode Offer(JsonObject answer) => Assert.Single((JsonArray)answer["offered"]!)!;

        Assert.Equal(("Board", "Ideas"), Both(Offer(list)));
        Speak("ru");
        Assert.Equal(("Доска", "Идеи"), Both(Offer(Ok("get_app_plugins"))));
        var package = Prepare();
        Assert.Equal("Доска", (string?)package["name"]);
        Ok("install_app_plugin", InstallOf(package));

        foreach (var (language, name, description) in new[] { ("ru", "Доска", "Идеи"), ("en", "Board", "Ideas") })
        {
            Speak(language);
            Assert.Equal((name, description), Both(Row(Ok("get_app_plugins"))));
            Assert.Equal(name, (string?)Assert.Single(_hosts[0].Plugins.Plugins())!["name"]);
        }
    }

    [Fact]
    public void A_critical_right_needs_its_own_consent_and_an_accepted_one_not_again()
    {
        WriteSource("1.0.0", "secrets", "rules");
        Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        var package = Prepare();
        Assert.Equal(["rules"], Texts(package["critical"]));

        Assert.Contains("rules", Refused("install_app_plugin", InstallOf(package)), StringComparison.Ordinal);
        Assert.Empty((JsonArray)Ok("get_app_plugins")["plugins"]!);
        Assert.Equal(["secrets", "rules"], Texts(Row(Ok("install_app_plugin", InstallOf(package, "rules")))["rights"]));

        WriteSource("1.1.0", "secrets", "rules");
        Assert.Equal("1.1.0", (string?)Row(Ok("install_app_plugin", InstallOf(Prepare())))["version"]);
    }

    [Fact]
    public void An_update_with_a_new_right_waits_for_the_consent_with_the_old_version()
    {
        WriteSource("1.0.0");
        Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        Ok("install_app_plugin", InstallOf(Prepare()));

        WriteSource("1.1.0", "secrets");
        var package = Prepare();

        Assert.Equal(("1.0.0", "1.1.0"), ((string?)package["from"], (string?)package["version"]));
        Assert.Equal(["secrets"], Texts(package["added"]));
        var row = Row(Ok("get_app_plugins"));
        Assert.Equal(("consent", "1.0.0", "1.1.0"), ((string?)row["state"], (string?)row["version"], (string?)row["latest"]));
        Assert.Empty(row["rights"]!.AsArray());
        Assert.Equal("consent", (string?)Assert.Single(_hosts[0].Plugins.Plugins())!["state"]);

        row = Row(Ok("install_app_plugin", InstallOf(package)));
        Assert.NotEqual("consent", (string?)row["state"]);
        Assert.Equal(["secrets"], Texts(row["rights"]));
    }

    /// <summary>A package with the right to agents; an agent is <c>name access tools…</c>.</summary>
    private void WriteAgents(string version, params string[] agents)
    {
        WriteSource(version, "agents");
        File.WriteAllText(Path.Combine(Source, "work.md"), "Work.");
        var file = Path.Combine(Source, "plugin.json");
        var manifest = AiflowJson.Read(file)!;
        manifest["agents"] = new JsonArray([.. agents.Select(a => a.Split(' ')).Select(a => (JsonNode)new JsonObject
        {
            ["name"] = a[0],
            ["title"] = $"The {a[0]}",
            ["description"] = "Works",
            ["instructions"] = "work.md",
            ["access"] = a[1],
            ["tools"] = new JsonArray([.. a[2..].Select(t => (JsonNode)t)]),
            ["result"] = new JsonObject { ["format"] = "text" },
            ["runs_on"] = new JsonArray(new JsonObject { ["cli"] = "claude" }),
        })]);
        manifest["checks"] = new JsonArray(new JsonObject { ["name"] = "polite", ["description"] = "Polite" });
        AiflowJson.Write(file, manifest);
    }

    [Theory]
    [InlineData("reader read other/look", null)]
    [InlineData("reader read", null)]
    [InlineData("reader read other/look|second read", null)]
    [InlineData("", null)]
    [InlineData("reader write other/look", """{"access":true,"foreign_tools":[]}""")]
    [InlineData("reader read other/look other/find", """{"access":false,"foreign_tools":["other/find"]}""")]
    [InlineData("reader read other/look|second write", """{"access":true,"foreign_tools":[]}""")]
    [InlineData("renamed read other/look", """{"access":false,"foreign_tools":["other/look"]}""")]
    public void An_update_asks_only_for_what_is_new_in_an_agent(string agents, string? added)
    {
        WriteAgents("1.0.0", "reader read other/look");
        Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        var first = Prepare();
        Assert.True((bool?)first["ask"]); // an install always asks
        Ok("install_app_plugin", InstallOf(first));

        WriteAgents("1.1.0", agents.Split('|', StringSplitOptions.RemoveEmptyEntries));
        var package = Prepare();

        Assert.Equal(added is not null, (bool?)package["ask"]);
        Assert.Empty(package["added"]!.AsArray()); // no new right
        Assert.Equal(added is null ? [] : [added], (package["agents"] as JsonArray ?? []).Select(a => a!["added"]?.ToJsonString()).OfType<string>());
        var row = Row(Ok("get_app_plugins"));
        Assert.Equal(added is not null, (string?)row["state"] == "consent");
        Assert.Equal("1.0.0", (string?)row["version"]); // the old version runs until then
        Assert.Equal("read", (string?)Assert.Single(row["agents"]!.AsArray())!["access"]);

        row = Row(Ok("install_app_plugin", InstallOf(package)));
        Assert.Equal("1.1.0", (string?)row["version"]);
        Assert.NotEqual("consent", (string?)row["state"]);
        Assert.False((bool?)Prepare()["ask"]);
    }

    [Fact]
    public void An_agent_that_comes_back_is_a_new_one()
    {
        WriteAgents("1.0.0", "writer write");
        Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        Ok("install_app_plugin", InstallOf(Prepare()));
        WriteAgents("1.1.0");
        Ok("install_app_plugin", InstallOf(Prepare()));
        Assert.False(AiflowJson.Read(StoreFile)!["plugins"]!["acme"]!.AsObject().ContainsKey("agents"));

        WriteAgents("1.2.0", "writer write");
        Assert.True((bool?)Prepare()["ask"]);
    }

    [Fact]
    public void The_window_and_the_row_show_the_agents_and_the_checks()
    {
        WriteAgents("1.0.0", "reader read other/look");
        Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        var package = Prepare();
        const string Agents = """[{"name":"reader","title":"The reader","description":"Works","access":"read","foreign_tools":["other/look"],"shared":false}]""";
        Assert.Equal((Agents, """[{"name":"polite","description":"Polite"}]"""), (package["agents"]!.ToJsonString(), package["checks"]!.ToJsonString()));

        var row = Row(Ok("install_app_plugin", InstallOf(package)));
        const string RunsOn = ""","runs_on":[{"cli":"claude","model":"","effort":""}]}]"""; // only of an installed plugin
        Assert.Equal((Agents[..^2] + RunsOn, """[{"name":"polite","description":"Polite"}]"""), (row["agents"]!.ToJsonString(), row["checks"]!.ToJsonString()));
        Assert.Equal("""{"reader":{"access":"read","tools":["other/look"]}}""", AiflowJson.Read(StoreFile)!["plugins"]!["acme"]!["agents"]!.ToJsonString());

        // its runs are tasks of the queue: the limit is there without the right to tasks
        Assert.Equal(10, (int?)row["task_limit"]);
        Assert.Equal(3, (int?)Row(Ok("set_app_plugin_task_limit", new JsonObject { ["id"] = "acme", ["value"] = 3 }))["task_limit"]);
    }

    [Fact]
    public void An_agent_that_others_may_start_from_now_on_needs_no_new_consent()
    {
        WriteAgents("1.0.0", "writer write");
        Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        Ok("install_app_plugin", InstallOf(Prepare()));

        WriteAgents("1.1.0", "writer write");
        var file = Path.Combine(Source, "plugin.json");
        var manifest = AiflowJson.Read(file)!;
        manifest["agents"]![0]!["shared"] = true;
        AiflowJson.Write(file, manifest);
        var package = Prepare();

        Assert.False((bool?)package["ask"]);
        Assert.True((bool?)Assert.Single(package["agents"]!.AsArray())!["shared"]);
    }

    /// <summary>The file of an aiflow without agents, and one with a damaged entry.</summary>
    [Fact]
    public void An_old_file_has_no_accepted_agents()
    {
        WriteAgents("1.0.0", "reader read", "writer write");
        Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        Ok("install_app_plugin", InstallOf(Prepare()));
        var json = AiflowJson.Read(StoreFile)!;
        json["plugins"]!["acme"]!.AsObject().Remove("agents");
        AiflowJson.Write(StoreFile, json);

        var next = Service();
        var package = Ok("prepare_app_plugin", new JsonObject { ["id"] = "acme", ["source"] = Source }, next)["package"]!;
        Assert.True((bool?)package["ask"]);
        Assert.Equal([false, true], package["agents"]!.AsArray().Select(a => a!["added"] is not null));

        json["plugins"]!["acme"]!["agents"] = new JsonObject { ["reader"] = new JsonObject { ["access"] = "all", ["tools"] = new JsonArray() } };
        AiflowJson.Write(StoreFile, json);
        Assert.Equal(400, Run("get_app_plugins", actions: Service()).Status);
    }

    private static JsonObject Choice(string? value, string agent = "reader", string id = "acme") =>
        new() { ["id"] = id, ["agent"] = agent, ["value"] = value is null ? null : JsonNode.Parse(value) };

    private static string? Chosen(JsonObject list, string agent = "reader") =>
        Row(list)["agents"]!.AsArray().Single(a => (string?)a!["name"] == agent)!["chosen"]?.ToJsonString();

    [Fact]
    public void The_choice_of_a_cli_stays_over_a_restart_and_an_update_and_goes_with_its_agent()
    {
        WriteAgents("1.0.0", "reader read", "writer write");
        Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        Assert.Null(Chosen(Ok("install_app_plugin", InstallOf(Prepare()))));
        Aiflow.Core.CliTools.CliRegistry.Current = Aiflow.Testing.TestCliPlugins.DefaultRegistry();

        const string Reader = """{"cli":"opencode","model":"acme/large","effort":"high"}""";
        const string Writer = """{"cli":"codex","model":"","effort":""}"""; // it is not on this computer: that can change
        Assert.Equal(Reader, Chosen(Ok("set_app_plugin_agent", Choice(Reader))));
        Assert.Equal(Writer, Chosen(Ok("set_app_plugin_agent", Choice("""{"cli":"codex"}""", "writer")), "writer"));
        Assert.Equal($$"""{"reader":{{Reader}},"writer":{{Writer}}}""", AiflowJson.Read(StoreFile)!["plugins"]!["acme"]!["runs_on"]!.ToJsonString());

        WriteAgents("1.1.0", "reader read");
        Assert.Equal(Reader, Chosen(Ok("install_app_plugin", InstallOf(Prepare()))));
        Assert.Equal(Reader, Chosen(Ok("get_app_plugins", actions: Service())));

        WriteAgents("1.2.0", "reader read", "writer write");
        var list = Ok("install_app_plugin", InstallOf(Prepare()));
        Assert.Equal((Reader, null), (Chosen(list), Chosen(list, "writer"))); // an agent that comes back is a new one

        Assert.Null(Chosen(Ok("set_app_plugin_agent", Choice(null))));
        Assert.Null(AiflowJson.Read(StoreFile)!["plugins"]!["acme"]!["runs_on"]);
    }

    [Fact]
    public void A_choice_that_no_run_could_use_is_refused_and_the_old_one_stays()
    {
        WriteAgents("1.0.0", "reader read");
        Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        Ok("install_app_plugin", InstallOf(Prepare()));
        Aiflow.Core.CliTools.CliRegistry.Current = Aiflow.Testing.TestCliPlugins.DefaultRegistry();
        const string Old = """{"cli":"claude","model":"haiku","effort":"low"}""";
        Ok("set_app_plugin_agent", Choice(Old));

        foreach (var (value, says) in new[]
        {
            ("""{"cli":"codex"}""", "Codex"), // it cannot only read
            ("""{"cli":"custom-mine"}""", "custom-mine"),
            ("""{"cli":"newer-cli"}""", "newer-cli"),
            ("""{"model":"opus"}""", "no cli"),
            ("""{"cli":"claude","effort":"endless"}""", "effort"),
            ("""{"cli":"opencode","model":"--yes"}""", "model"),
            ("""{"cli":"opencode","model":7}""", "model"),
            ("\"claude\"", "value"),
        })
        {
            Assert.Contains(says, Refused("set_app_plugin_agent", Choice(value)), StringComparison.Ordinal);
        }

        Assert.Contains("lost", Refused("set_app_plugin_agent", Choice(Old, "lost")), StringComparison.Ordinal);
        Assert.Contains("nobody", Refused("set_app_plugin_agent", Choice(Old, id: "nobody")), StringComparison.Ordinal);
        Assert.Contains("value", Refused("set_app_plugin_agent", new JsonObject { ["id"] = "acme", ["agent"] = "reader" }), StringComparison.Ordinal);
        Assert.Equal(403, Run("set_app_plugin_agent", Choice(null), "remote:bob", _actions).Status);
        Assert.Equal(Old, Chosen(Ok("get_app_plugins")));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"reader":"claude"}""")]
    [InlineData("""{"reader":{"cli":"claude","model":"opus"}}""")]
    [InlineData("""{"reader":{"cli":"","model":"","effort":""}}""")]
    public void A_choice_with_a_wrong_shape_is_a_damaged_file(string runsOn)
    {
        WriteAgents("1.0.0", "reader read");
        Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        Ok("install_app_plugin", InstallOf(Prepare()));
        var json = AiflowJson.Read(StoreFile)!;
        json["plugins"]!["acme"]!["runs_on"] = JsonNode.Parse(runsOn);
        AiflowJson.Write(StoreFile, json);

        Assert.Equal(400, Run("get_app_plugins", actions: Service()).Status);
    }

    [Fact]
    public void Off_stays_off_after_a_restart_and_an_update()
    {
        WriteSource("1.0.0");
        Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        Ok("install_app_plugin", InstallOf(Prepare()));
        Assert.Equal("off", (string?)Row(Ok("enable_app_plugin", new JsonObject { ["id"] = "acme", ["enabled"] = false }))["state"]);
        Refused("enable_app_plugin", new JsonObject { ["id"] = "acme" }); // a body without the flag turns nothing off

        var row = Row(Ok("get_app_plugins", actions: Service()));
        Assert.Equal(("off", false), ((string?)row["state"], (bool?)row["enabled"]));

        WriteSource("1.1.0");
        Assert.Equal("off", (string?)Row(Ok("install_app_plugin", InstallOf(Prepare())))["state"]);

        Assert.Empty((JsonArray)Ok("remove_app_plugin", new JsonObject { ["id"] = "acme", ["data"] = true })["plugins"]!);
        Assert.Contains("acme", Refused("restart_app_plugin", new JsonObject { ["id"] = "acme" }), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tasks.create")]
    [InlineData("agents.shared")]
    public void The_user_changes_the_task_limit_and_an_update_keeps_it(string right)
    {
        WriteSource("1.0.0", right);
        Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        Assert.Equal(10, (int?)Row(Ok("install_app_plugin", InstallOf(Prepare())))["task_limit"]);
        JsonObject Limit(JsonNode? value) => new() { ["id"] = "acme", ["value"] = value };

        Assert.Equal(3, (int?)Row(Ok("set_app_plugin_task_limit", Limit(3)))["task_limit"]);
        foreach (var wrong in new JsonNode?[] { 0, 101, 2.5, "5", null })
        {
            Refused("set_app_plugin_task_limit", Limit(wrong));
        }

        WriteSource("1.1.0", right);
        var row = Row(Ok("install_app_plugin", InstallOf(Prepare())));
        Assert.Equal(("1.1.0", 3), ((string?)row["version"], (int?)row["task_limit"]));

        WriteSource("1.2.0");
        Assert.False(Row(Ok("install_app_plugin", InstallOf(Prepare()))).ContainsKey("task_limit"));
        Assert.Contains("tasks.create", Refused("set_app_plugin_task_limit", Limit(3)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_journal_is_there_for_the_right_and_a_pass_fills_it()
    {
        AiflowJson.Write(Path.Combine(Home, "projects.json"), new JsonObject { ["projects"] = new JsonArray(new JsonObject { ["root"] = Root }) });
        var folder = Path.GetDirectoryName(StoreFile)!;
        var file = Path.Combine(folder, EventJournal.FileName);
        WriteSource("1.0.0");
        Ok("add_app_plugin_source", new JsonObject { ["value"] = Source });
        Ok("install_app_plugin", InstallOf(Prepare()));
        Add("before");
        _hosts[0].TickProject(Root, forced: true, many: false);
        Assert.False(File.Exists(file));

        WriteSource("1.1.0", "events");
        Ok("install_app_plugin", InstallOf(Prepare()));
        Add("later");
        _hosts[0].TickProject(Root, forced: true, many: false);
        using (var journal = new EventJournal(folder, () => [], Clock, _ => { }))
        {
            Assert.Equal("later", Assert.Single((await journal.ReadAsync("acme", 100, TimeSpan.Zero, default)).Events).Task);
        }

        Ok("remove_app_plugin", new JsonObject { ["id"] = "acme", ["data"] = true });
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void A_damaged_file_is_told_and_stays_as_it_is()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StoreFile)!);
        File.WriteAllText(StoreFile, "{\"schema\":1,");

        Assert.Contains(StoreFile, Refused("get_app_plugins"), StringComparison.Ordinal);
        WriteSource("1.0.0");
        Refused("add_app_plugin_source", new JsonObject { ["value"] = Source });
        Assert.Equal("{\"schema\":1,", File.ReadAllText(StoreFile));
        Assert.Empty(_hosts[0].Plugins.Plugins());

        File.WriteAllText(StoreFile, """{"schema":1,"sources":[],"plugins":{}}""");
        Assert.Empty((JsonArray)Ok("get_app_plugins")["plugins"]!);
    }

    [Fact]
    public void Ids_that_are_paths_reach_no_file()
    {
        AiflowJson.Write(StoreFile, Json("""
            {"schema":1,"sources":[],"plugins":{"../up":{"version":"1.0.0","api":"1.0","entry":"A.dll","folder":"f","source":"","sha256":"","enabled":false,"rights":[]}}}
            """));

        Refused("get_app_plugins");
        Refused("get_app_plugin_log", new JsonObject { ["id"] = "../up" });
    }

    [Fact]
    public void The_panel_without_the_service_has_no_plugins() =>
        Assert.Equal(400, Run("get_app_plugins").Status);

    [Fact]
    public async Task Secrets_are_of_one_plugin_and_need_the_right()
    {
        var file = Path.Combine(Home, "secrets.json");
        var calls = new PluginApiCalls(["secrets"], file);

        await calls.AnswerAsync("secrets.set", new JsonObject { ["name"] = "token", ["value"] = "s3cret" }, default);
        Assert.Equal("s3cret", (string?)await calls.AnswerAsync("secrets.get", new JsonObject { ["name"] = "token" }, default));
        Assert.Equal(["token"], Texts(await calls.AnswerAsync("secrets.names", [], default)));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }

        await calls.AnswerAsync("secrets.remove", new JsonObject { ["name"] = "token" }, default);
        Assert.Null(await calls.AnswerAsync("secrets.get", new JsonObject { ["name"] = "token" }, default));
        foreach (var method in new[] { "tasks.list", "install", "" })
        {
            Assert.Equal(PluginCallException.Right,
                (await Assert.ThrowsAsync<PluginCallException>(() => calls.AnswerAsync(method, [], default))).Code);
        }
    }

    [Fact]
    public void The_log_loses_its_older_half()
    {
        var path = Path.Combine(Home, "log.txt");
        var log = new PluginLog(path, max: 2000);

        for (var i = 0; i < 200; i++)
        {
            log.Write($"line {i}");
        }

        var text = File.ReadAllText(path);
        Assert.InRange(text.Length, 500, 2000);
        Assert.EndsWith("line 199\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("line 0\n", text, StringComparison.Ordinal);
        Assert.EndsWith("line 199\n", PluginLog.Tail(path, 100), StringComparison.Ordinal);
    }
}
