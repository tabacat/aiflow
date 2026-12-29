using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.PluginHost;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>The waits of the supervisor; tests give short ones.</summary>
public sealed record PluginTimes
{
    /// <summary>How long a plugin may start.</summary>
    public TimeSpan Start { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The time between two pings.</summary>
    public TimeSpan Ping { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>A plugin that does not answer a ping so long hangs.</summary>
    public TimeSpan Silence { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The waits before the 1st, 2nd and 3rd restart; after them the plugin stays stopped.</summary>
    public IReadOnlyList<TimeSpan> Restarts { get; init; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];

    /// <summary>So much work clears the count of the restarts.</summary>
    public TimeSpan Clear { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>How long a plugin may stop; then its processes are killed.</summary>
    public TimeSpan Stop { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a check waits for a plugin that starts.</summary>
    public TimeSpan CheckWait { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>What a runner needs to run its plugin.</summary>
/// <param name="Command">The program and the arguments of the process of a plugin (<c>aiflow plugin-host</c>).</param>
/// <param name="Folder">The files of the package.</param>
/// <param name="Data">The data folder, also the working folder of the process.</param>
public sealed record PluginLaunch(IReadOnlyList<string> Command, InstalledPlugin Plugin, string Folder, string Data, PluginApiCalls Api,
    PluginLog Log, PluginTimes Times);

/// <summary>
/// Keeps the process of one plugin running: starts it, asks it whether it lives, starts it again after a failure and gives up
/// after the last restart. Nothing here throws into the service, and nothing waits on a thread of a queue pass.
/// </summary>
public sealed class PluginRunner
{
    public const string Starting = "starting";
    public const string Running = "running";
    public const string Failed = "failed";
    public const string Off = "off";

    private readonly PluginLaunch _launch;
    private readonly Action _changed;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private volatile Status _status = new(Starting, string.Empty, string.Empty);

    /// <summary>Starts the plugin. <paramref name="changed"/>: its state changed.</summary>
    public PluginRunner(PluginLaunch launch, Action changed)
    {
        (_launch, _changed) = (launch, changed);
        _loop = Task.Run(LoopAsync);
    }

    /// <summary><see cref="Starting"/>, <see cref="Running"/>, <see cref="Failed"/> or <see cref="Off"/>.</summary>
    public string State => _status.State;

    /// <summary>Why it failed, or empty.</summary>
    public string Error => _status.Error;

    /// <summary>The address of the page of the plugin while its process runs, or empty. Each start gives another one.</summary>
    public string Page => _status.Page;

    /// <summary>The way to the tools of the plugin while its process runs, or null. Each start gives another one.</summary>
    public ToolChannel? Tools => _status.Tools;

    /// <summary>The way to the checks of the plugin, as <see cref="Tools"/>.</summary>
    public CheckChannel? Checks => _status.Checks;

    /// <summary>The way to the CLI integration of the plugin while its process runs, or null.</summary>
    public CliChannel? Cli => _status.Cli;

    /// <summary>Stops the plugin; ends when its process is gone.</summary>
    public async Task StopAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
    }

    private async Task LoopAsync()
    {
        var restarts = 0;
        while (true)
        {
            Set(Starting);
            var failure = await RunAsync().ConfigureAwait(false);
            if (_stop.IsCancellationRequested)
            {
                break;
            }

            restarts = failure.Worked >= _launch.Times.Clear ? 0 : restarts;
            if (failure.Final || restarts >= _launch.Times.Restarts.Count)
            {
                _launch.Log.Write("[aiflow] " + L($"плагин остановлен: {failure.Reason}", $"the plugin is stopped: {failure.Reason}"));
                Set(Failed, failure.Reason);
                return;
            }

            var wait = _launch.Times.Restarts[restarts++];
            _launch.Log.Write("[aiflow] " + L($"{failure.Reason}; перезапуск через {wait.TotalSeconds:0} с",
                $"{failure.Reason}; restart in {wait.TotalSeconds:0} s"));
            Set(Starting, failure.Reason);
            try
            {
                await Task.Delay(wait, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        Set(Off);
    }

    /// <summary>One life of the process: → why it ended.</summary>
    private async Task<Failure> RunAsync()
    {
        var worked = new Stopwatch();
        Process? process = null;
        var output = Task.CompletedTask;
        try
        {
            var (pipe, token, tabToken) = (Secret(), Secret(), Secret());
            await using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            Directory.CreateDirectory(_launch.Data);
            process = Launch();
            output = Task.WhenAll(_launch.Log.FollowAsync(process.StandardOutput), _launch.Log.FollowAsync(process.StandardError));
            var ended = process.WaitForExitAsync(CancellationToken.None);
            // stdin stays open: its end tells the process that the service is gone
            await process.StandardInput.WriteAsync(new JsonObject { ["pipe"] = pipe, ["token"] = token }.ToJsonString() + "\n").ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);

            using var starting = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            starting.CancelAfter(_launch.Times.Start);
            PluginConnection? connection = null;
            try
            {
                connection = await Before(ended, ConnectAsync(server, token, tabToken, starting.Token)).ConfigureAwait(false);
                var port = JsonRead.Int(await Before(ended, connection.CallAsync("start", [], starting.Token)).ConfigureAwait(false));
                worked.Start();
                Set(new Status(Running, string.Empty, port is null ? string.Empty : $"http://localhost:{port}/{tabToken}/", new ToolChannel(connection),
                    new CheckChannel(connection), _launch.Plugin.Rights.Contains(PluginRights.Cli) ? new CliChannel(connection) : null));
                await WatchAsync(connection, ended).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
            {
                throw new PluginCallException(PluginCallException.Failed, worked.IsRunning
                    ? L($"плагин не отвечает {_launch.Times.Silence.TotalSeconds:0} с", $"the plugin does not answer for {_launch.Times.Silence.TotalSeconds:0} s")
                    : L($"плагин не запустился за {_launch.Times.Start.TotalSeconds:0} с", $"the plugin did not start in {_launch.Times.Start.TotalSeconds:0} s"));
            }
            finally
            {
                if (_stop.IsCancellationRequested && connection is not null)
                {
                    await AskToStopAsync(connection, ended).ConfigureAwait(false);
                }

                connection?.Dispose();
            }

            return new Failure(string.Empty, worked.Elapsed);
        }
        catch (PluginCallException e)
        {
            return new Failure(e.Message, worked.Elapsed, Final: e.Code == PluginCallException.Load);
        }
#pragma warning disable CA1031 // whatever it is, it is the failure of this plugin and not of the service
        catch (Exception e)
#pragma warning restore CA1031
        {
            return new Failure(e.Message, worked.Elapsed);
        }
        finally
        {
            if (process is not null)
            {
                ProcessRunner.KillTree(process);
                // the kill only asks for the end; until then Windows keeps the files of the package
                await Task.WhenAny(process.WaitForExitAsync(CancellationToken.None), Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
                await Task.WhenAny(output, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
                process.Dispose();
            }
        }
    }

    private Process Launch()
    {
        var info = new ProcessStartInfo(_launch.Command[0])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = _launch.Data,
        };
        foreach (var arg in _launch.Command.Skip(1))
        {
            info.ArgumentList.Add(arg);
        }

        try
        {
            return Process.Start(info) ?? throw new PluginCallException(PluginCallException.Failed, _launch.Command[0]);
        }
        catch (Win32Exception e)
        {
            throw new PluginCallException(PluginCallException.Failed, L($"процесс плагина не запустился: {e.Message}", $"the process of the plugin did not start: {e.Message}"));
        }
    }

    private async Task<PluginConnection> ConnectAsync(NamedPipeServerStream server, string token, string tabToken, CancellationToken cancellation)
    {
        await server.WaitForConnectionAsync(cancellation).ConfigureAwait(false);
        var lines = new JsonLines(server);
        var given = JsonRead.AsString((await lines.ReadAsync(cancellation).ConfigureAwait(false))?["token"]) ?? string.Empty;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(token)))
        {
            throw new PluginCallException(PluginCallException.Failed, L("к каналу плагина подключился чужой процесс", "a foreign process connected to the channel of the plugin"));
        }

        await lines.WriteAsync(new JsonObject
        {
            ["id"] = _launch.Plugin.Id,
            ["version"] = _launch.Plugin.Version,
            ["folder"] = _launch.Folder,
            ["entry"] = _launch.Plugin.Entry,
            ["data"] = _launch.Data,
            ["language"] = Lang.Current,
            ["rights"] = PluginStore.Texts(_launch.Plugin.Rights),
            ["tab_token"] = tabToken,
        }, cancellation).ConfigureAwait(false);
        return new PluginConnection(lines, _launch.Api.AnswerAsync);
    }

    /// <summary>Asks the plugin whether it lives until it fails or the service stops it.</summary>
    private async Task WatchAsync(PluginConnection connection, Task ended)
    {
        while (true)
        {
            var pause = Task.Delay(_launch.Times.Ping, _stop.Token);
            await Before(ended, Task.WhenAny(pause, connection.Completion)).ConfigureAwait(false);
            _stop.Token.ThrowIfCancellationRequested();
            using var silence = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            silence.CancelAfter(_launch.Times.Silence);
            await Before(ended, connection.CallAsync("ping", [], silence.Token)).ConfigureAwait(false);
        }
    }

    private async Task AskToStopAsync(PluginConnection connection, Task ended)
    {
        using var limit = new CancellationTokenSource(_launch.Times.Stop);
        try
        {
            await Before(ended, connection.CallAsync("stop", [], limit.Token)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is PluginCallException or OperationCanceledException)
        {
            // it failed to stop or takes too long: its processes are killed now
            _launch.Log.Write("[aiflow] " + (e is OperationCanceledException
                ? L($"плагин не остановился за {_launch.Times.Stop.TotalSeconds:0} с", $"the plugin did not stop in {_launch.Times.Stop.TotalSeconds:0} s")
                : e.Message));
        }
    }

    /// <summary>The result of <paramref name="work"/>, or a failure at once when the process of the plugin ends first.</summary>
    private static async Task<T> Before<T>(Task ended, Task<T> work)
    {
        try
        {
            if (await Task.WhenAny(work, ended).ConfigureAwait(false) == work)
            {
                return await work.ConfigureAwait(false);
            }
        }
        catch (PluginCallException e) when (e.Code == PluginCallException.Closed)
        {
            // the channel closes a moment before the process is gone
        }

        _ = work.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        throw new PluginCallException(PluginCallException.Failed, L("процесс плагина завершился", "the process of the plugin ended"));
    }

    private static string Secret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private void Set(string state, string error = "") => Set(new Status(state, error, string.Empty));

    private void Set(Status status)
    {
        _status = status;
        _changed();
    }

    private sealed record Status(string State, string Error, string Page, ToolChannel? Tools = null, CheckChannel? Checks = null,
        CliChannel? Cli = null);

    /// <summary>The end of a process. <paramref name="Final"/>: another start gives the same.</summary>
    private sealed record Failure(string Reason, TimeSpan Worked, bool Final = false);
}
