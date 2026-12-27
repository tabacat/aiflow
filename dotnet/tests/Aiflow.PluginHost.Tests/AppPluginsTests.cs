using System.Diagnostics;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Service;
using Aiflow.Service.Plugins;
using Aiflow.Testing;

namespace Aiflow.PluginHost.Tests;

/// <summary>From a source to a running process: the plugins of the service with the real <c>aiflow plugin-host</c>.</summary>
public sealed class AppPluginsTests : IDisposable
{
    private const string Id = "acme-test";

    private readonly Packages _packages = new();
    private readonly string _home = Directory.CreateTempSubdirectory("aiflow-plugins-").FullName;
    private AppPlugins _plugins;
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
        OwnVersion = "9.0.0",
        PluginRights = new PluginRights(new PluginRight("secrets", "Aiflow.Plugin.Secrets"), new PluginRight("tab", "Aiflow.Plugin.Tab"),
            new PluginRight("acme", "Aiflow.Plugin.Acme")), // one more than the plugin asks for at first
    }, _home, () => Interlocked.Increment(ref _changes), _ => { });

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

    private string Install(string address)
    {
        var package = _plugins.Prepare(Id, address);
        _plugins.Install((string)package["token"]!, []);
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
        Assert.Equal(["secrets", "tab"], package["rights"]!.AsArray().Select(r => (string?)r));
        Assert.Contains("files", package["touches"]!.AsArray().Select(r => (string?)r));
        Assert.Empty((JsonArray)List()["plugins"]!);
        Assert.False(Directory.Exists(Folder)); // nothing is installed or run before the consent

        _plugins.Install((string)package["token"]!, []);
        UntilState("running");
        Assert.Empty((JsonArray)List()["offered"]!);
        Assert.Contains("hello from acme-test", _plugins.Log(Id), StringComparison.Ordinal);
        Assert.Throws<AiflowError>(() => _plugins.Install((string)package["token"]!, []));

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
        _plugins.Install((string)package["token"]!, []);

        UntilState("running");
        Assert.Equal("1.1.0", (string?)Row()["version"]);
        Assert.Null(Row()["latest"]);
        Assert.StartsWith("1.1.0-", Path.GetFileName(Assert.Single(Directory.GetDirectories(Path.Combine(Folder, "versions")))), StringComparison.Ordinal);
        Assert.Contains("hello from acme-test 1.1.0", _plugins.Log(Id), StringComparison.Ordinal);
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
