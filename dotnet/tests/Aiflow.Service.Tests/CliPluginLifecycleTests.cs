using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Service;
using Aiflow.Service.Plugins;
using Xunit;

namespace Aiflow.Service.Tests;

public sealed class CliPluginLifecycleTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), $"aiflow-cli-plugin-test-{Guid.NewGuid():N}");

    public CliPluginLifecycleTests()
    {
        Directory.CreateDirectory(_home);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_home, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void OfficialCatalog_SeedsOnceAndStaysRemoved()
    {
        using var plugins = new AppPlugins(new ServiceSeams(), _home, () => { }, _ => { });
        plugins.EnsureOfficialCatalog();

        var store = new PluginStore(_home);
        var file1 = store.Read();
        Assert.True(file1.CatalogSeeded);
        Assert.Contains(AppPlugins.OfficialCatalog, file1.Sources);

        // User removes the official catalog
        plugins.RemoveSource(AppPlugins.OfficialCatalog);
        Assert.DoesNotContain(AppPlugins.OfficialCatalog, new PluginStore(_home).Read().Sources);

        // Next startup must NOT re-add it
        using var plugins2 = new AppPlugins(new ServiceSeams(), _home, () => { }, _ => { });
        plugins2.EnsureOfficialCatalog();
        Assert.DoesNotContain(AppPlugins.OfficialCatalog, new PluginStore(_home).Read().Sources);
    }

    [Fact]
    public void PluginStore_RetainsActiveVersionFolderDuringUpdateAndPrunesAfterExit()
    {
        var store = new PluginStore(_home);
        var v1Dir = Path.Combine(store.Versions("cli-sample"), "1.0.0-aaaaaaaa");
        var v2Dir = Path.Combine(store.Versions("cli-sample"), "1.1.0-bbbbbbbb");
        Directory.CreateDirectory(v1Dir);
        Directory.CreateDirectory(v2Dir);
        File.WriteAllText(Path.Combine(v1Dir, "marker.txt"), "v1");
        File.WriteAllText(Path.Combine(v2Dir, "marker.txt"), "v2");

        // Write an active hosted session referencing v1Dir
        var hostedDir = Path.Combine(_home, "sessions", "hosted");
        Directory.CreateDirectory(hostedDir);
        var sessionFile = Path.Combine(hostedDir, "sample-1234.json");
        AiflowJson.Write(sessionFile, new JsonObject
        {
            ["sid"] = "sample-1234",
            ["status"] = "running",
            ["launch"] = new JsonObject { ["plugin_folder"] = v1Dir },
        });

        using var plugins = new AppPlugins(new ServiceSeams(), _home, () => { }, _ => { });
        var v2Plugin = new InstalledPlugin("cli-sample", new PluginHost.PluginText("Sample", "Sample"),
            new PluginHost.PluginText("", ""), "1.1.0", new PluginHost.PluginApi(1, 6), "Sample.dll",
            "1.1.0-bbbbbbbb", "local", "bbbbbbbb", true, [PluginHost.PluginRights.Cli], null);

        // Update cleanup must retain v1Dir while session is running
        plugins.DropOldVersions(v2Plugin);
        Assert.True(Directory.Exists(v1Dir));
        Assert.True(Directory.Exists(v2Dir));

        // Once session stops, v1Dir is pruned
        AiflowJson.Write(sessionFile, new JsonObject
        {
            ["sid"] = "sample-1234",
            ["status"] = "stopped",
            ["launch"] = new JsonObject { ["plugin_folder"] = v1Dir },
        });
        plugins.DropOldVersions(v2Plugin);
        Assert.False(Directory.Exists(v1Dir));
        Assert.True(Directory.Exists(v2Dir));
    }
}
