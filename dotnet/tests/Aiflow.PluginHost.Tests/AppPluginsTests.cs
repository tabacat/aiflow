using System.Diagnostics;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin.Agents.Tools;
using Aiflow.Service;
using Aiflow.Service.Plugins;
using Aiflow.Testing;

namespace Aiflow.PluginHost.Tests;

/// <summary>A test of this collection changes <c>AIFLOW_LANG</c> of the process: nothing else runs beside it.</summary>
[CollectionDefinition(nameof(OwnLanguage), DisableParallelization = true)]
public sealed class OwnLanguage;

/// <summary>From a source to a running process: the plugins of the service with the real <c>aiflow plugin-host</c>.</summary>
[Collection(nameof(OwnLanguage))]
public sealed class AppPluginsTests : IDisposable
{
    private const string Id = "acme-test";

    private readonly Packages _packages = new();
    private readonly string _home = Directory.CreateTempSubdirectory("aiflow-plugins-").FullName;
    private AppPlugins _plugins;
    private readonly List<PluginProject> _projects = [];
    private readonly ToastQueue _toasts = new(new ServiceSeams { ShowToasts = _ => { } }, new Server.Modes.ChangeFeed());
    private readonly FakeGh _gh = new();
    private int _changes;

    public AppPluginsTests() => _plugins = Service();

    private string Folder => Path.Combine(_home, "app-plugins", Id);

    public void Dispose()
    {
        _plugins.Dispose();
        _packages.Dispose();
        TempDirs.Delete(_home);
    }

    private AppPlugins Service() => new(new ServiceSeams
    {
        PluginCommand = [Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "aiflow.exe" : "aiflow"), "plugin-host"],
        PluginTimes = new PluginTimes { Restarts = [] },
        Gh = _ => _gh,
        OwnVersion = "9.0.0",
        PluginRights = new PluginRights([.. Packages.Rights.Select(r => PluginRights.App.Find(r)!),
            new PluginRight("acme", "Aiflow.Plugin.Acme")]), // one more than the plugin asks for at first
    }, _home, () => Interlocked.Increment(ref _changes), _ => { }, new PluginAccess(() => _projects, _ => { }, _toasts, () => new ToastPanel(string.Empty)));

    /// <summary>The service ends and starts again.</summary>
    private void Again()
    {
        _plugins.Dispose();
        _plugins = Service();
        _plugins.Start();
    }

    private JsonObject List() => _plugins.List(TimeSpan.FromSeconds(30));

    private JsonObject Row() => (JsonObject)Assert.Single((JsonArray)List()["plugins"]!)!;

    private void UntilState(string state)
    {
        var watch = Stopwatch.StartNew();
        while ((string?)Row()["state"] != state)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"not {state}: {Row().ToJsonString()}");
            Thread.Sleep(50);
        }
    }

    private string UntilFile(string name)
    {
        var path = Path.Combine(Folder, "data", name);
        var watch = Stopwatch.StartNew();
        while (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"no {name}: {_plugins.Log(Id)}");
            Thread.Sleep(50);
        }

        Thread.Sleep(200); // the plugin can still be writing
        return File.ReadAllText(path).Trim();
    }

    private string Install(string address)
    {
        var package = _plugins.Prepare(Id, address);
        _plugins.Install((string)package["token"]!, Packages.Critical);
        return (string)package["version"]!;
    }

    [Fact]
    public void Installs_runs_after_a_restart_turns_off_and_goes()
    {
        var source = _packages.Copy("dev");
        _plugins.AddSource(source);
        var offer = Assert.Single((JsonArray)List()["offered"]!)!;
        Assert.Equal((Id, "1.0.0", source), ((string?)offer["id"], (string?)offer["version"], (string?)offer["source"]));

        var package = _plugins.Prepare(Id, source);
        Assert.Equal(Packages.Rights, package["rights"]!.AsArray().Select(r => (string?)r));
        Assert.Contains("files", package["touches"]!.AsArray().Select(r => (string?)r));
        Assert.Empty((JsonArray)List()["plugins"]!);
        Assert.False(Directory.Exists(Folder)); // nothing is installed or run before the consent

        Assert.Equal(Packages.Critical, package["critical"]!.AsArray().Select(r => (string?)r));
        Assert.All(Packages.Critical, right => // a critical right that the user did not tick
            Assert.Contains(right, Assert.Throws<AiflowError>(() => _plugins.Install((string)package["token"]!, [.. Packages.Critical.Except([right])])).Message, StringComparison.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(Folder, "versions")));

        _plugins.Install((string)package["token"]!, Packages.Critical);
        UntilState("running");
        Assert.Empty((JsonArray)List()["offered"]!);
        Assert.Contains("hello from acme-test", _plugins.Log(Id), StringComparison.Ordinal);
        Assert.Throws<AiflowError>(() => _plugins.Install((string)package["token"]!, Packages.Critical));

        Again();
        UntilState("running");
        Assert.True(_changes > 0);

        _plugins.Enable(Id, false);
        Assert.Equal("off", (string?)Row()["state"]);
        Again();
        Assert.Equal("off", (string?)Row()["state"]);
        Assert.Equal(2, File.ReadAllLines(Path.Combine(Folder, "data", "started")).Length);

        _plugins.Enable(Id, true);
        UntilState("running");
        _plugins.Remove(Id, data: false);
        Assert.Empty((JsonArray)List()["plugins"]!);
        Assert.False(Directory.Exists(Path.Combine(Folder, "versions")));
        Assert.True(File.Exists(Path.Combine(Folder, "secrets.json")));

        Install(source);
        UntilState("running");
        _plugins.Remove(Id, data: true);
        Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public void An_update_takes_the_place_of_the_running_version()
    {
        var source = _packages.Copy("dev");
        _plugins.AddSource(source);
        Install(source);
        UntilState("running");
        Assert.Null(Row()["latest"]);

        var manifest = Path.Combine(source, "plugin.json");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"1.0.0\"", "\"1.1.0\"", StringComparison.Ordinal));
        _plugins.RefreshNow();
        Assert.Equal(("1.0.0", "1.1.0"), ((string?)Row()["version"], (string?)Row()["latest"]));

        var package = _plugins.Prepare(Id, source);
        Assert.Equal("1.0.0", (string?)package["from"]);
        Assert.Empty((JsonArray)package["added"]!);
        Assert.Equal("running", (string?)Row()["state"]); // no new right: the update waits for nobody
        _plugins.Install((string)package["token"]!, Packages.Critical);

        UntilState("running");
        Assert.Equal("1.1.0", (string?)Row()["version"]);
        Assert.Null(Row()["latest"]);
        Assert.StartsWith("1.1.0-", Path.GetFileName(Assert.Single(Directory.GetDirectories(Path.Combine(Folder, "versions")))), StringComparison.Ordinal);
        Assert.Contains("hello from acme-test 1.1.0", _plugins.Log(Id), StringComparison.Ordinal);
    }

    /// <summary>On Windows a file in use keeps its folder.</summary>
    [Fact]
    public void A_folder_that_is_in_use_for_a_moment_is_deleted()
    {
        var folder = _packages.Copy("old");
        var used = File.Open(Path.Combine(folder, "plugin.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = new Thread(() => // not a task: the other tests can hold all threads of the pool for seconds
        {
            Thread.Sleep(300);
            used.Dispose();
        });
        release.Start();

        PluginPackages.Delete(folder);

        release.Join();
        Assert.False(Directory.Exists(folder));
    }

    private JsonObject? Tab() => (JsonObject?)Assert.Single(_plugins.Plugins())!["tab"];

    [Fact]
    public void The_state_has_the_page_also_while_an_update_waits_for_the_consent()
    {
        var source = _packages.Copy("dev");
        _plugins.AddSource(source);
        Install(source);
        UntilState("running");
        var page = (string?)Tab()!["page"];
        Assert.StartsWith("http://localhost:", page, StringComparison.Ordinal);
        Assert.Null(Tab()!["error"]);

        var manifest = Path.Combine(source, "plugin.json");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"tab\"", "\"tab\", \"acme\"", StringComparison.Ordinal));
        _plugins.Prepare(Id, source);
        Assert.Equal("consent", (string?)Assert.Single(_plugins.Plugins())!["state"]);
        Assert.Equal(page, (string?)Tab()!["page"]);

        _plugins.Enable(Id, false);
        Assert.Equal("{}", Tab()!.ToJsonString());

        _plugins.Dispose();
        var file = Path.Combine(_home, "app-plugins", "plugins.json");
        var json = JsonNode.Parse(File.ReadAllText(file))!;
        json["plugins"]![Id]!["rights"] = new JsonArray("secrets");
        File.WriteAllText(file, json.ToJsonString());
        Again();
        Assert.Null(Tab());
    }

    /// <summary>The app was updated and has another API than the installed plugin.</summary>
    [Fact]
    public void A_plugin_of_another_api_is_not_started_and_says_what_to_update()
    {
        var source = _packages.Copy("dev");
        _plugins.AddSource(source);
        Install(source);
        UntilState("running");
        _plugins.Dispose();
        var file = Path.Combine(_home, "app-plugins", "plugins.json");
        var json = JsonNode.Parse(File.ReadAllText(file))!;
        json["plugins"]![Id]!["api"] = "2.0";
        File.WriteAllText(file, json.ToJsonString());

        Again();
        _plugins.Restart(Id);
        Thread.Sleep(1000); // a process would have started

        Assert.Equal("incompatible", (string?)Row()["state"]);
        Assert.Matches("Обновите aiflow|Update aiflow", (string?)Row()["error"]);
        Assert.Equal((null, (string?)Row()["error"]), ((string?)Tab()!["page"], (string?)Tab()!["error"]));
        Assert.Single(File.ReadAllLines(Path.Combine(Folder, "data", "started")));
    }

    [Fact]
    public void A_task_of_the_plugin_gives_its_event_after_a_restart_of_the_service()
    {
        using var project = new TempProject();
        _projects.Add(PluginProject.Of(project.Root));
        var mode = Path.Combine(Folder, "data", "mode");
        Directory.CreateDirectory(Path.GetDirectoryName(mode)!);
        File.WriteAllText(mode, "queue");
        var source = _packages.Copy("dev");
        _plugins.AddSource(source);
        Install(source);

        Assert.Equal("paint-the-fence True queued idea-1", UntilFile("queued"));
        Assert.Equal(Id, (string?)project.Store.Task("paint-the-fence")!["queued_by"]!["plugin"]);
        Assert.Equal("aiflow · Acme Test", Assert.Single(_toasts.Items).Title);

        File.WriteAllText(mode, "listen"); // no pass has told the journal about the task
        Again();

        Assert.Equal("task.queued paint-the-fence idea-1 False", UntilFile("events"));
        Again();
        UntilState("running");
        Thread.Sleep(1000); // an unconfirmed event would have come again
        Assert.Single(File.ReadAllLines(Path.Combine(Folder, "data", "events")));
    }

    [Fact]
    public async Task A_running_plugin_is_named_in_the_language_of_the_moment()
    {
        var old = Environment.GetEnvironmentVariable("AIFLOW_LANG");
        try
        {
            Environment.SetEnvironmentVariable("AIFLOW_LANG", "en");
            var source = _packages.Copy("dev", m => m["name"] = new JsonObject { ["en"] = "Acme Test", ["ru"] = "Тест Acme" });
            _plugins.AddSource(source);
            Install(source);
            UntilState("running");

            foreach (var (language, name) in new[] { ("en", "Acme Test"), ("ru", "Тест Acme") })
            {
                Environment.SetEnvironmentVariable("AIFLOW_LANG", language); // the process of the plugin runs on
                var answer = await CallAsync("idea", Id, arguments: new JsonObject { ["do"] = "notify" });

                Assert.False(answer.IsError, answer.Text);
                Assert.Equal($"aiflow · {name}", _toasts.Items[^1].Title);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("AIFLOW_LANG", old);
        }
    }

    private Task<ToolResult> CallAsync(string tool, string caller, bool readOnly = false, JsonNode? arguments = null, string plugin = Id) =>
        _plugins.Tools.CallAsync(plugin, tool, arguments, new ToolCaller(caller, "analyst", readOnly), new ToolContext { Project = "webshop", Task = "paint" });

    /// <summary>`idea` reads and is shared, `publish` writes and is not.</summary>
    [Fact]
    public async Task The_service_says_who_may_call_a_tool()
    {
        var source = _packages.Copy("dev");
        _plugins.AddSource(source);
        var shown = _plugins.Prepare(Id, source)["tools"]!.ToJsonString();
        Assert.Equal("""[{"name":"idea","description":"Finds an idea by its number","access":"read","shared":true},"""
            + """{"name":"publish","description":"Publishes an idea","access":"write","shared":false}]""", shown);
        Install(source);
        UntilState("running");
        Assert.Equal(shown, Row()["tools"]!.ToJsonString());

        var own = await CallAsync("publish", Id, arguments: new JsonObject { ["title"] = "Забор" });
        Assert.False(own.IsError, own.Text);
        Assert.Contains("publish project=webshop task=paint agent=analyst", own.Text, StringComparison.Ordinal);
        Assert.Contains("""{"title":"Забор"}""", own.Text, StringComparison.Ordinal);
        Assert.Equal(ToolResult.Ok("idea webshop  paint  acme-flow analyst"), await CallAsync("idea", "acme-flow", readOnly: true));

        async Task Refused(string says, Task<ToolResult> call)
        {
            var answer = await call;
            Assert.True(answer.IsError);
            Assert.Contains(says, answer.Text, StringComparison.Ordinal);
        }

        await Refused("publish", CallAsync("publish", "acme-flow"));
        await Refused("analyst", CallAsync("publish", Id, readOnly: true));
        await Refused("lost", CallAsync("lost", Id));
        await Refused("acme-lost", CallAsync("idea", Id, plugin: "acme-lost"));
        await Refused("JSON", CallAsync("idea", Id, arguments: new JsonArray()));
        await Refused("256", CallAsync("idea", Id, arguments: new JsonObject { ["text"] = new string('x', 300_000) }));

        _plugins.Enable(Id, false);
        await Refused(Id, CallAsync("idea", Id));
        Assert.Equal(shown, Row()["tools"]!.ToJsonString());
    }

    [Fact]
    public async Task A_run_calls_the_tools_in_its_name_and_a_reading_one_changes_nothing()
    {
        _plugins.AddSource(_packages.Copy("dev"));
        Install(Assert.Single(_plugins.List(TimeSpan.FromSeconds(30))["offered"]!.AsArray())!["source"]!.GetValue<string>());
        UntilState("running");
        using var project = new TempProject();
        var secrets = new Dictionary<string, string>();
        void Task(string id, string access)
        {
            project.Store.SaveTask(new JsonObject { ["id"] = id, ["state"] = TaskStates.AgentWorking });
            var files = AgentRunFiles.Of(project.Store, id);
            files.Create(new AgentRun
            {
                Plugin = Id,
                Agent = "analyst",
                Access = access,
                Tools = [new AgentRunTool("find", Id, "idea", "Finds", null, 20), new AgentRunTool("publish", Id, "publish", "Publishes", null, 20)],
                Format = AgentRun.PlainText,
            }, "Work.", null);
            secrets[id] = files.NewSession();
        }

        Task("look", AgentAccess.Read);
        Task("paint", AgentAccess.Write);
        var copy = Directory.CreateDirectory(Path.Combine(project.Root, ".claude", "worktrees", "paint")).FullName;
        var calls = new AgentRunCalls(() => [project.Root], _plugins.Tools);
        Task<ToolResult> RunAsync(string task, string tool) =>
            calls.AnswerAsync(AgentRunCalls.Request(AgentRunCalls.Call, project.Root, task, secrets[task], tool, new JsonObject { ["title"] = "Fence" }));

        // the project, its folder, the task and the working copy come from the run, not from the agent
        var key = PluginProject.Of(project.Root).Id;
        Assert.Equal(ToolResult.Ok($"idea {key} {project.Root} look {project.Root} {Id} analyst"), await RunAsync("look", "find"));
        Assert.Equal(ToolResult.Ok($"idea {key} {project.Root} paint {copy} {Id} analyst"), await RunAsync("paint", "find"));

        var refused = await RunAsync("look", "publish");
        Assert.True(refused.IsError);
        Assert.Contains("analyst", refused.Text, StringComparison.Ordinal);
        var written = await RunAsync("paint", "publish");
        Assert.False(written.IsError, written.Text);

        // a tool that an update or the user took away: the agent hears it, the run goes on
        _plugins.Enable(Id, false);
        Assert.True((await RunAsync("look", "find")).IsError);
    }

    [Fact]
    public async Task A_plugin_without_the_right_has_no_tools()
    {
        var source = _packages.Copy("dev", m =>
        {
            m.Remove("tools");
            m["rights"] = new JsonArray([.. Packages.Rights.Except(["agents.tools"]).Select(r => (JsonNode)r)]);
        });
        File.WriteAllText(Path.Combine(source, "Aiflow.TestPlugin.dll"), "not a library, and so without the contract");
        _plugins.AddSource(source);
        Assert.Null(_plugins.Prepare(Id, source)["tools"]);
        Install(source);

        Assert.Null(Row()["tools"]);
        Assert.True((await CallAsync("idea", Id)).IsError);
    }

    [Fact]
    public void A_plugin_approves_a_plan_under_its_own_name()
    {
        using var project = new TempProject();
        _projects.Add(PluginProject.Of(project.Root));
        _gh.AddPr(7, "paint");
        project.Store.SaveTask(new JsonObject { ["id"] = "paint", ["title"] = "Paint", ["state"] = "plan_review", ["pr"] = 7, ["plan_at"] = "2026-01-01T10:00:00Z" });
        Directory.CreateDirectory(Path.Combine(Folder, "data"));
        File.WriteAllText(Path.Combine(Folder, "data", "mode"), "approve");
        var source = _packages.Copy("dev");
        _plugins.AddSource(source);
        Install(source);

        Assert.Equal($"paint False 0 not_possible {project.Store.Config()["max_rounds"]}", UntilFile("approved"));

        Assert.Contains("plan-approved", _gh.Labels(7));
        var task = project.Store.Task("paint")!;
        Assert.True((bool)task["plan_approved"]!);
        var entry = Assert.Single(task["history"]!.AsArray())!;
        Assert.Equal("plugin:" + Id, (string?)entry["by"]);
        Assert.Contains("Acme Test", (string?)entry["note"], StringComparison.Ordinal);
    }

    [Fact]
    public void A_failed_plugin_starts_again_by_the_button()
    {
        var source = _packages.Copy("dev");
        Directory.CreateDirectory(Path.Combine(Folder, "data"));
        File.WriteAllText(Path.Combine(Folder, "data", "mode"), "fail");
        _plugins.AddSource(source);
        Install(source);
        UntilState("failed");
        Assert.Contains("the board is closed", (string?)Row()["error"], StringComparison.Ordinal);
        Assert.Contains("the board is closed", (string?)Tab()!["error"], StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(Folder, "data", "mode"), string.Empty);
        _plugins.Restart(Id);

        UntilState("running");
        Assert.Null(Row()["error"]);
    }
}
