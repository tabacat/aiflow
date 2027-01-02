using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin.Agents.Tools;
using Aiflow.Service;
using Aiflow.Service.Plugins;
using Aiflow.Testing;

namespace Aiflow.PluginHost.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PluginHostProcessCollection
{
    public const string Name = "PluginHostProcess";
}

/// <summary>The supervisor with the real process <c>aiflow plugin-host</c> and the test plugin.</summary>
[Collection(PluginHostProcessCollection.Name)]
public sealed class RunnerTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private static readonly string Exe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "takt.exe" : "takt");

    private static readonly PluginTimes Quick = new()
    {
        Ping = TimeSpan.FromMilliseconds(200),
        Silence = TimeSpan.FromSeconds(10),
        Restarts = [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50)],
        Stop = TimeSpan.FromSeconds(3),
    };

    private readonly string _dir = Directory.CreateTempSubdirectory("aiflow-runner-").FullName;
    private readonly List<PluginRunner> _runners = [];

    private string Data => Path.Combine(_dir, "data");

    private string LogFile => Path.Combine(_dir, "log.txt");

    private string LogText => PluginLog.Tail(LogFile, 1 << 20);

    // read with every share: the plugin may be adding its line at this moment
    private List<int> Starts => File.Exists(Path.Combine(Data, "started"))
        ? [.. Encoding.UTF8.GetString(AiflowJson.ReadShared(Path.Combine(Data, "started")))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)]
        : [];

    public void Dispose()
    {
        Task.WaitAll([.. _runners.Select(r => r.StopAsync())]);
        TempDirs.Delete(_dir);
    }

    private PluginRunner Start(string mode = "", PluginTimes? times = null, string[]? rights = null, string? folder = null)
    {
        Directory.CreateDirectory(Data);
        File.WriteAllText(Path.Combine(Data, "mode"), mode);
        rights ??= Packages.Rights;
        var plugin = new InstalledPlugin("acme-test", new("Acme"), new(string.Empty), "1.0.0", PluginApi.Current, Packages.TestPlugin, "1", _dir, "00", true, rights);
        var runner = new PluginRunner(new PluginLaunch([Exe, "plugin-host"], plugin, folder ?? Packages.Built, Data,
            new PluginApiCalls(rights, Path.Combine(_dir, "secrets.json"), NoProjectsAsync), new PluginLog(LogFile), times ?? Quick), () => { });
        _runners.Add(runner);
        return runner;
    }

    private static Task<JsonNode?> NoProjectsAsync(string method, JsonObject args, CancellationToken cancellation) =>
        Task.FromResult<JsonNode?>(method == "projects.list" ? new JsonArray() : new JsonObject());

    private void Until(Func<bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < Limit, $"{what}; the log:\n{LogText}");
            Thread.Sleep(20);
        }
    }

    private void UntilState(PluginRunner runner, string state) => Until(() => runner.State == state, $"not {state} but {runner.State} {runner.Error}");

    private static bool Alive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    [Fact]
    public async Task Starts_with_its_secrets_and_log_and_stops()
    {
        var runner = Start();
        UntilState(runner, PluginRunner.Running);
        Assert.True(Alive(Assert.Single(Starts)));
        Thread.Sleep(500); // some pings
        Assert.Equal(PluginRunner.Running, runner.State);

        await runner.StopAsync();

        Assert.Equal(PluginRunner.Off, runner.State);
        Until(() => !Alive(Starts[0]), "the process is alive");
        Assert.Equal("yes", File.ReadAllText(Path.Combine(Data, "stopped")));
        Assert.Contains("hello from acme-test 1.0.0", LogText, StringComparison.Ordinal);
        Assert.Contains("a line of the console", LogText, StringComparison.Ordinal);
        Assert.Equal("s3cret", (string?)JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "secrets.json")))!["token"]);
    }

    private static async Task<string> AskAsync(string page, string path)
    {
        var address = new Uri(page + path);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, new UriBuilder(address) { Host = "127.0.0.1" }.Uri);
        request.Headers.Host = address.Authority;
        using var answer = await http.SendAsync(request);
        return $"{(int)answer.StatusCode} {await answer.Content.ReadAsStringAsync()}";
    }

    [Fact]
    public async Task The_page_is_there_while_the_process_runs_and_each_start_gives_a_new_address()
    {
        var first = Start();
        UntilState(first, PluginRunner.Running);
        var page = first.Page;
        Assert.Matches("^http://localhost:[0-9]+/[0-9a-f]{32}/$", page);
        Assert.Contains("Acme Test", await AskAsync(page, string.Empty), StringComparison.Ordinal);
        Assert.Equal("200 GET ", await AskAsync(page, "api/echo"));

        await first.StopAsync();
        Assert.Equal(string.Empty, first.Page);
        await Assert.ThrowsAsync<HttpRequestException>(() => AskAsync(page, string.Empty));

        var second = Start();
        UntilState(second, PluginRunner.Running);
        Assert.NotEqual(new Uri(page).AbsolutePath, new Uri(second.Page).AbsolutePath);
    }

    [Fact]
    public void A_page_that_cannot_be_served_is_a_failed_start()
    {
        using var packages = new Packages();
        var folder = packages.Copy("nopage");
        Directory.Delete(Path.Combine(folder, "tab"), recursive: true);

        var runner = Start(times: Quick with { Restarts = [] }, folder: folder);

        UntilState(runner, PluginRunner.Failed);
        Assert.Equal(string.Empty, runner.Page);
        Assert.NotEqual(string.Empty, runner.Error);
    }

    [Fact]
    public void Gives_up_after_three_restarts_with_the_reason()
    {
        var runner = Start("crash");

        UntilState(runner, PluginRunner.Failed);

        Assert.Equal(4, Starts.Count);
        Assert.NotEqual(string.Empty, runner.Error);
        Assert.Contains("the clock fell down", LogText, StringComparison.Ordinal);
    }

    [Fact]
    public void Enough_work_clears_the_count_of_the_restarts()
    {
        var runner = Start("crash", Quick with { Clear = TimeSpan.Zero });

        Until(() => Starts.Count > 5, "no more restarts");

        Assert.NotEqual(PluginRunner.Failed, runner.State);
    }

    [Fact]
    public void A_failed_start_tells_what_the_plugin_said()
    {
        var runner = Start("fail", Quick with { Restarts = [] });

        UntilState(runner, PluginRunner.Failed);

        Assert.Contains("the board is closed", runner.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_plugin_that_took_every_thread_is_a_hang_and_its_process_goes()
    {
        var runner = Start("hang", Quick with { Restarts = [], Silence = TimeSpan.FromSeconds(2) });

        UntilState(runner, PluginRunner.Failed);

        Until(() => !Alive(Starts[0]), "the process is alive");
    }

    [Fact]
    public async Task A_plugin_that_does_not_stop_is_killed()
    {
        var runner = Start("slow-stop", Quick with { Stop = TimeSpan.FromMilliseconds(500) });
        UntilState(runner, PluginRunner.Running);

        await runner.StopAsync().WaitAsync(Limit);

        Until(() => !Alive(Starts[0]), "the process is alive");
    }

    [Fact]
    public void A_plugin_that_cannot_be_loaded_is_not_started_again()
    {
        var runner = Start(rights: Packages.Rights[1..]);

        UntilState(runner, PluginRunner.Failed);

        Assert.Contains("secrets", runner.Error, StringComparison.Ordinal);
        Assert.Empty(Starts);
        Assert.Single(LogText.Split('\n'), line => line.Contains("[takt]", StringComparison.Ordinal));
    }

    private static Task<ToolResult> CallAsync(PluginRunner runner, string folder, string tool, string input = "{}") => runner.Tools!.CallAsync(
        PluginManifest.Read(folder).Tools.Single(t => t.Name == tool), new ToolCall { Tool = tool, Input = input }, CancellationToken.None);

    /// <summary>The process lives on: the same one after more than the allowed silence, so its pings were answered.</summary>
    private void AssertLives(PluginRunner runner)
    {
        Thread.Sleep(Quick.Silence + TimeSpan.FromSeconds(1));
        Assert.Equal(PluginRunner.Running, runner.State);
        Assert.True(Alive(Assert.Single(Starts)));
    }

    [Fact]
    public async Task After_a_timeout_of_a_script_and_of_a_method_the_plugin_goes_on()
    {
        using var packages = new Packages();
        var folder = packages.Copy("slow", m => m["tools"]!.AsArray().ToList().ForEach(t => t!["timeout"] = 2));
        File.WriteAllText(Path.Combine(folder, "tools", "publish.sh"), "sleep 300");
        File.WriteAllText(Path.Combine(folder, "tools", "publish.ps1"), "Start-Sleep 300");
        var runner = Start(folder: folder);
        UntilState(runner, PluginRunner.Running);

        var answers = await Task.WhenAll(CallAsync(runner, folder, "publish"), CallAsync(runner, folder, "idea", """{"do":"wait"}""")).WaitAsync(Limit);

        Assert.All(answers, a => Assert.True(a.IsError));
        Assert.Contains("publish", answers[0].Text, StringComparison.Ordinal);
        AssertLives(runner);
        Assert.False((await CallAsync(runner, folder, "idea")).IsError);
    }

    [Fact]
    public async Task The_ninth_call_waits_and_the_pings_do_not()
    {
        var runner = Start();
        UntilState(runner, PluginRunner.Running);
        var waiting = Path.Combine(Data, "waiting");
        int Waiting() => File.Exists(waiting) ? AiflowJson.ReadShared(waiting).Count(b => b == (byte)'\n') : 0;

        // more than the channel answers at the same time
        List<Task<ToolResult>> calls = [.. Enumerable.Range(0, 40).Select(_ => CallAsync(runner, Packages.Built, "idea", """{"do":"wait"}"""))];
        AssertLives(runner);
        Assert.Equal(PluginTool.Parallel, Waiting());
        Assert.DoesNotContain(calls, c => c.IsCompleted);

        File.WriteAllText(Path.Combine(Data, "go"), "go");
        Assert.All(await Task.WhenAll(calls).WaitAsync(Limit), a => Assert.False(a.IsError, a.Text));
        Assert.Equal(40, Waiting());
    }

    [Fact]
    public async Task A_restart_ends_the_call_with_the_reason_and_it_is_not_repeated()
    {
        var runner = Start();
        UntilState(runner, PluginRunner.Running);
        var waits = CallAsync(runner, Packages.Built, "idea", """{"do":"wait"}""");
        Until(() => File.Exists(Path.Combine(Data, "waiting")), "no call");

        var exits = await CallAsync(runner, Packages.Built, "idea", """{"do":"exit"}""").WaitAsync(Limit);

        Assert.True(exits.IsError);
        Assert.Equal(exits, await waits.WaitAsync(Limit));
        Until(() => Starts.Count == 2 && runner.State == PluginRunner.Running, "no restart");
        Assert.Single(File.ReadAllLines(Path.Combine(Data, "waiting")));
        Assert.False((await CallAsync(runner, Packages.Built, "idea")).IsError);
    }

    [Fact]
    public void A_tool_without_a_method_is_a_failed_start_that_names_it()
    {
        using var packages = new Packages();
        var folder = packages.Copy("lost", m => m["tools"]!.AsArray().Add(new JsonObject { ["name"] = "lost", ["description"] = "Lost", ["access"] = "read" }));

        var runner = Start(folder: folder);

        UntilState(runner, PluginRunner.Failed);
        Assert.Contains("lost", runner.Error, StringComparison.Ordinal);
        Assert.Single(Starts); // another start gives the same
    }

    /// <summary>The service is the parent of a real process and goes away: by the end of stdin or by the end of the pipe alone.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_process_ends_with_the_service(bool byStdin)
    {
        Directory.CreateDirectory(Data);
        var pipe = "aiflow-test-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var process = Process.Start(new ProcessStartInfo(Exe, "plugin-host") { RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true })!;
        process.BeginOutputReadLine();
        await process.StandardInput.WriteLineAsync(new JsonObject { ["pipe"] = pipe, ["token"] = "acme" }.ToJsonString());
        await process.StandardInput.FlushAsync();
        await server.WaitForConnectionAsync().WaitAsync(Limit);
        using var lines = new JsonLines(server);
        using var connection = await StartedAsync(lines, Packages.Rights);

        if (byStdin)
        {
            process.StandardInput.Close();
        }
        else
        {
            connection.Dispose();
        }

        await process.WaitForExitAsync().WaitAsync(Limit);
        Assert.Equal("yes", File.ReadAllText(Path.Combine(Data, "stopped")));
    }

    private async Task<PluginConnection> StartedAsync(JsonLines lines, string[] rights)
    {
        Assert.Equal("acme", (string?)(await lines.ReadAsync())!["token"]);
        await lines.WriteAsync(new JsonObject
        {
            ["id"] = "acme-test",
            ["version"] = "1.0.0",
            ["folder"] = Packages.Built,
            ["entry"] = Packages.TestPlugin,
            ["data"] = Data,
            ["language"] = "en",
            ["tab_token"] = "acme",
            ["rights"] = new JsonArray([.. rights.Select(r => (JsonNode)r)]),
        });
        var connection = new PluginConnection(lines, new PluginApiCalls(rights, Path.Combine(_dir, "secrets.json"), NoProjectsAsync).AnswerAsync);
        await connection.CallAsync("start", []).WaitAsync(Limit);
        return connection;
    }

    [Theory]
    [InlineData("plans.approve", "Aiflow.Plugin.Plans.Approve")]
    [InlineData("paths.allow", "Aiflow.Plugin.Paths.Allow")]
    [InlineData("merge", "Aiflow.Plugin.Merge")]
    [InlineData("settings.security", "Aiflow.Plugin.Settings.Security")]
    public void The_process_does_not_load_a_critical_contract_without_its_right(string right, string contract)
    {
        var runner = Start("approve", Quick with { Restarts = [] }, [.. Packages.Rights.Except([right])]);

        UntilState(runner, PluginRunner.Failed);

        Assert.Contains(contract, runner.Error + LogText, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(Data, "approved")));
    }

    [Fact]
    public async Task A_child_process_without_redirected_stdin_does_not_deadlock()
    {
        var runner = Start();
        UntilState(runner, PluginRunner.Running);

        var watch = Stopwatch.StartNew();
        var answer = await CallAsync(runner, Packages.Built, "idea", """{"do":"child"}""").WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(answer.IsError, answer.Text);
        Assert.Contains("git version", answer.Text, StringComparison.OrdinalIgnoreCase);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(25), $"child took {watch.Elapsed}");
    }

    [Fact]
    public void The_command_alone_does_nothing()
    {
        var stderr = new StringWriter();

        Assert.Equal(2, HostProcess.Run(new MemoryStream(), stderr));
        Assert.Contains("only the takt service", stderr.ToString(), StringComparison.Ordinal);
    }

    /// <summary>The process believes that it has the right, the service knows better.</summary>
    [Theory]
    [InlineData("secrets", "secrets.get")]
    [InlineData("projects", "projects.list")]
    [InlineData("tasks.read", "tasks.read.list")]
    [InlineData("tasks.read", "tasks.read.get")]
    [InlineData("tasks.create", "tasks.create.enqueue")]
    [InlineData("events", "events.read")]
    [InlineData("events", "events.confirm")]
    [InlineData("notifications", "notifications.show")]
    [InlineData("agents", "agents.run")]
    [InlineData("agents", "agents.get")]
    [InlineData("agents.shared", "agents.shared.list")]
    [InlineData("agents.shared", "agents.shared.problem")]
    [InlineData("agents.shared", "agents.shared.run")]
    [InlineData("agents.shared", "agents.shared.get")]
    [InlineData("plans.approve", "plans.approve.list")]
    [InlineData("plans.approve", "plans.approve.approve")]
    [InlineData("paths.allow", "paths.allow.list")]
    [InlineData("paths.allow", "paths.allow.allow")]
    [InlineData("merge", "merge.get")]
    [InlineData("merge", "merge.request")]
    [InlineData("settings.security", "settings.security.get")]
    [InlineData("settings.security", "settings.security.change")]
    [InlineData("settings.security", "settings.security.auto_approval")]
    public async Task The_service_refuses_a_call_without_the_right_by_itself(string right, string method)
    {
        var calls = new PluginApiCalls([.. Packages.Rights.Except([right])], Path.Combine(_dir, "secrets.json"), NoProjectsAsync);

        var error = await Assert.ThrowsAsync<PluginCallException>(() => calls.AnswerAsync(method, new JsonObject { ["name"] = "token" }, default));

        Assert.Equal(PluginCallException.Right, error.Code);
        Assert.Matches($"[«\"]{right}[»\"]", error.Message);
    }
}
