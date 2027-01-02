using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Queue.Dispatch;
using Aiflow.Testing;

namespace Aiflow.Tests;

/// <summary>
/// <c>aiflow serve</c>: real processes of <see cref="FakeServer"/> on real ports.
/// </summary>
public sealed class ServeCommandTests : CliCase
{
    public ServeCommandTests()
    {
        Add("live", new JsonObject { ["kind"] = "session" });
    }

    public override void Dispose()
    {
        ServeProcesses.Stop(Store, "live");
        base.Dispose();
    }

    private static string Server() => FakeServer.Listen("{port}");

    private static int FreePort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private JsonObject Entry(string name = "dev") => (JsonObject)ServeFile.Entries(Store, "live")[name]!;

    [Fact]
    public void Start_list_and_stop()
    {
        var server = Server();
        var port = 0;
        var code = 1;
        var output = string.Empty;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            port = FreePort();
            (code, output, _) = Run("serve", "live", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--wait", "20", "--", server);
            if (code == 0)
            {
                break;
            }
        }

        Assert.Equal(0, code);
        Assert.StartsWith($"dev: http://localhost:{port}/ (pid ", output, StringComparison.Ordinal);
        Assert.Equal((long)port, JsonRead.Int(Entry()["port"]));
        Assert.True(ServeProcesses.PortOpen(port));
        Assert.Equal($"dev: http://localhost:{port}/ работает\n", Run("serve", "live", "--list").Out);
        Assert.Equal("Остановлены: dev\n", Run("serve", "live", "--stop").Out);
        TestWait.WaitUntil(
            () => !ServeProcesses.PortOpen(port) && !File.Exists(ServeFile.ServePath(Store, "live")),
            TimeSpan.FromSeconds(15),
            $"Served process on port {port} did not stop cleanly.");
        Assert.False(ServeProcesses.PortOpen(port));
        Assert.False(File.Exists(ServeFile.ServePath(Store, "live")));
    }

    [Fact]
    public void Free_port_skips_a_busy_one()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, ServeProcesses.PortFirst));
            socket.Listen();
        }
        catch (SocketException)
        {
            // something of this machine holds it already: it is busy all the same
        }

        Assert.NotEqual(ServeProcesses.PortFirst, ServeProcesses.FreePort(Store));
    }

    [Fact]
    public void A_command_that_exits_reports_the_log_and_returns_1()
    {
        var (code, output, _) = Run("serve", "live", "--wait", "20", "--", FakeServer.Print("boom"));

        Assert.Equal(1, code);
        Assert.StartsWith("Процесс завершился, не открыв порт ", output, StringComparison.Ordinal);
        Assert.Contains("boom", output, StringComparison.Ordinal);
        Assert.Empty(ServeFile.Entries(Store, "live"));
    }

    [Fact]
    public void Dev_server_setting_is_the_default_command()
    {
        SetConfig(new JsonObject { ["dev_server"] = Server() });

        Assert.Equal(0, Run("serve", "live", "--wait", "20").Code);
        Assert.Contains("--listen", JsonRead.Str(Entry()["cmd"]), StringComparison.Ordinal);
    }

    [Fact]
    public void The_command_after_the_separator_keeps_its_own_options()
    {
        // the process prints its arguments and exits: the log shows what it got
        var (code, output, _) = Run(["serve", "live", "--name", "web", "--wait", "20", "--", FakeServer.Exe, "--print",
            "--port", "{port}", "--host"]);

        Assert.Equal(1, code);
        Assert.Contains("serve-web.log", output, StringComparison.Ordinal);
        Assert.Matches(@"args: --port \d+ --host", output);
    }

    [Fact]
    public void Start_twice_without_a_port_keeps_the_port_and_url()
    {
        var server = Server();

        Assert.Equal(0, Run("serve", "live", "--wait", "20", "--", server).Code);
        var first = Entry();
        // an open handle keeps the id of the first process taken: Windows would give it to the new one else
        using var process = Process.GetProcessById((int)JsonRead.Int(first["pid"])!.Value);
        _ = process.SafeHandle;
        Assert.Equal(0, Run("serve", "live", "--wait", "20", "--", server).Code);
        var second = Entry();

        Assert.Equal(JsonRead.Int(first["port"]), JsonRead.Int(second["port"]));
        Assert.Equal(JsonRead.Str(first["url"]), JsonRead.Str(second["url"]));
        Assert.NotEqual(JsonRead.Int(first["pid"]), JsonRead.Int(second["pid"]));
    }

    [Fact]
    public void A_finished_task_refuses_start_but_lists_and_stops()
    {
        Patch("live", new JsonObject { ["state"] = "merged" });

        var start = Run("serve", "live", "--", "npm run dev");

        Assert.Equal((1, "takt: задача live уже закончена\n"), (start.Code, start.Err));
        Assert.Equal("Процессов нет.\n", Run("serve", "live", "--list").Out);
        Assert.Equal("Остановлены: ничего\n", Run("serve", "live", "--stop").Out);
    }

    [Fact]
    public void Process_name_is_checked()
    {
        var (code, _, err) = Run("serve", "live", "--name", "Web Server", "--", "npm run dev");

        Assert.Equal((1, "takt: имя процесса 'web server': латиница, цифры, - и _\n"), (code, err));
    }

    [Fact]
    public void Falls_back_to_ui_preview_when_dev_server_is_unset()
    {
        var webDir = Path.Combine(Store.Root, ".takt", "worktrees", "live", "web");
        Directory.CreateDirectory(webDir);
        SetConfig(new JsonObject { ["ui_preview"] = new JsonObject { ["command"] = Server(), ["dir"] = "web" } });

        var (code, stdout, err) = Run("serve", "live", "--wait", "20");

        Assert.Equal((0, string.Empty), (code, err));
        Assert.StartsWith("preview: http://localhost:", stdout);
        var entry = Entry("preview");
        Assert.Equal(Path.GetFullPath(webDir), JsonRead.Str(entry["cwd"]));
    }

    [Fact]
    public void Dev_server_takes_precedence_over_ui_preview()
    {
        SetConfig(new JsonObject
        {
            ["dev_server"] = Server(),
            ["ui_preview"] = new JsonObject { ["command"] = "echo wrong", ["dir"] = "missing-dir" },
        });

        var (code, stdout, err) = Run("serve", "live", "--wait", "20");

        Assert.Equal((0, string.Empty), (code, err));
        Assert.StartsWith("dev: http://localhost:", stdout);
        Assert.NotNull(Entry("dev"));
    }

    [Fact]
    public void Explicit_name_and_dir_override_ui_preview_defaults()
    {
        var customDir = Path.Combine(Store.Root, "custom");
        Directory.CreateDirectory(customDir);
        SetConfig(new JsonObject { ["ui_preview"] = new JsonObject { ["command"] = Server(), ["dir"] = "missing-dir" } });

        var (code, stdout, err) = Run("serve", "live", "--name", "web", "--dir", customDir, "--wait", "20");

        Assert.Equal((0, string.Empty), (code, err));
        Assert.StartsWith("web: http://localhost:", stdout);
        var entry = Entry("web");
        Assert.Equal(Path.GetFullPath(customDir), JsonRead.Str(entry["cwd"]));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("does-not-exist")]
    public void Invalid_or_missing_ui_preview_dir_fails_with_error(string dir)
    {
        SetConfig(new JsonObject { ["ui_preview"] = new JsonObject { ["command"] = Server(), ["dir"] = dir } });

        var (code, _, err) = Run("serve", "live");

        Assert.Equal(1, code);
        Assert.Contains("ui_preview.dir", err);
    }
}
