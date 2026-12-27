using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Aiflow.Service;
using Aiflow.Service.Plugins;
using Aiflow.Testing;

namespace Aiflow.PluginHost.Tests;

/// <summary>The plugin of <c>app-plugins/RecurringTasks</c> from its build output to a task in the queue; its rules have tests of their own.</summary>
public sealed class RecurringTasksTests : IDisposable
{
    private const string Id = "recurring-tasks";

    private readonly string _home = Directory.CreateTempSubdirectory("aiflow-recurring-").FullName;
    private readonly TempProject _project = new();
    private readonly AppPlugins _plugins;

    public RecurringTasksTests()
    {
        var toasts = new ToastQueue(new ServiceSeams { ShowToasts = _ => { } }, new Server.Modes.ChangeFeed());
        var project = PluginProject.Of(_project.Root);
        _plugins = new AppPlugins(new ServiceSeams
        {
            PluginCommand = [Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "aiflow.exe" : "aiflow"), "plugin-host"],
            PluginTimes = new PluginTimes { Restarts = [] },
            OwnVersion = "9.0.0",
        }, _home, () => { }, _ => { }, new PluginAccess(() => [project], _ => { }, toasts, () => new ToastPanel(string.Empty)));
    }

    public void Dispose()
    {
        _plugins.Dispose();
        _project.Dispose();
        TempDirs.Delete(_home);
    }

    /// <summary>The address of the page of the running plugin.</summary>
    private Uri Install()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory); // .../bin/<configuration>/net10.0
        var source = Path.Combine(RepoPaths.Root, "dotnet", "app-plugins", "RecurringTasks", "bin", output.Parent!.Name, output.Name);
        _plugins.AddSource(source);
        _plugins.Install((string)_plugins.Prepare(Id, source)["token"]!, []);
        for (var watch = Stopwatch.StartNew(); ; Thread.Sleep(50))
        {
            if ((string?)Assert.Single(_plugins.Plugins())!["tab"]?["page"] is { } page)
            {
                return new Uri(page);
            }

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"no page: {_plugins.Log(Id)}");
        }
    }

    /// <summary>A request as the page sends it.</summary>
    private static async Task<JsonNode> PostAsync(Uri page, string path, object body)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var request = new HttpRequestMessage(HttpMethod.Post, new UriBuilder(new Uri(page, "api/" + path)) { Host = "127.0.0.1" }.Uri);
        request.Headers.Host = page.Authority;
        request.Headers.Add("Origin", page.GetLeftPart(UriPartial.Authority));
        request.Content = JsonContent.Create(body);
        using var answer = await http.SendAsync(request);
        var text = await answer.Content.ReadAsStringAsync();
        Assert.True(answer.IsSuccessStatusCode, $"{path}: {(int)answer.StatusCode} {text}");
        return JsonNode.Parse(text)!;
    }

    [Fact]
    public async Task Run_now_on_the_page_puts_a_task_into_the_queue()
    {
        var page = Install();
        var made = await PostAsync(page, "records", new
        {
            name = "Update the libraries",
            project = PluginProject.Of(_project.Root).Id,
            text = "Update them all.",
            schedule = new { kind = "cron", cron = "0 0 1 1 *" },
        });
        var id = (string)made["record"]!["id"]!;

        var run = (await PostAsync(page, $"records/{id}/run", new { }))["runs"]![0]!;

        var task = _project.Store.Task((string)run["task"]!)!;
        Assert.Equal("Update the libraries", (string?)task["title"]);
        Assert.Equal((Id, $"{id}-1"), ((string?)task["queued_by"]!["plugin"], (string?)task["queued_by"]!["key"]));
    }
}
