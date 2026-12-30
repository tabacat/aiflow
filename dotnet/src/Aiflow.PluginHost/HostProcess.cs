using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin;
using Aiflow.Plugin.Agents;
using Aiflow.Plugin.Agents.Tools;

namespace Aiflow.PluginHost;

/// <summary>
/// The process of one plugin (<c>takt plugin-host</c>; only the service starts it). The first line of stdin is
/// <c>{pipe, token}</c>. The process connects to the pipe, sends the token and gets <c>{id, version, folder, entry, data,
/// language, rights, tab_token}</c>; then the service calls <c>start</c>, <c>ping</c>, <c>tool</c> (<c>{call, limit_ms}</c> →
/// <c>{text, is_error}</c>), <c>check</c> (<c>{call, limit_ms}</c> → <c>{outcome, reason}</c>) and <c>stop</c>, and the plugin
/// calls the API. The answer of <c>start</c> is the port of the page of the plugin (<see cref="TabServer"/>), or null without the
/// right <c>tab</c>. The output of the process is the log of the plugin.
/// <para>The process does not outlive the service: it ends when the pipe closes or stdin ends. The service keeps stdin open
/// for that alone. A plugin that has taken every thread of the pool stops the reading of the pipe, but stdin has a thread of
/// its own.</para>
/// </summary>
public static class HostProcess
{
    /// <summary>How long a plugin may finish its work after the service is gone.</summary>
    private static readonly TimeSpan LastWork = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan Connect = TimeSpan.FromSeconds(20);

    private const int StdInputHandle = -10;
    private const uint HandleFlagInherit = 1;
    private const uint GenericRead = 0x80000000;
    private const uint FileShareReadWrite = 3;
    private const uint OpenExisting = 3;

    public static int Run(Stream stdin, TextWriter stderr, bool detachOsStdin = false)
    {
        var input = new StreamReader(stdin, new UTF8Encoding(false));
        if (!AiflowJson.TryParse(input.ReadLine() ?? string.Empty, out var node) || node is not JsonObject start
            || JsonRead.AsString(start["pipe"]) is not { Length: > 0 } pipe || JsonRead.AsString(start["token"]) is not { Length: > 0 } token)
        {
            stderr.Write("takt plugin-host: only the takt service starts it\n");
            return 2;
        }

        Console.SetIn(TextReader.Null); // stdin is the life line of the process, not for the plugin
        if (detachOsStdin && OperatingSystem.IsWindows())
        {
            DetachOsStdin();
        }
        using var stopping = new CancellationTokenSource();
        var session = new Session(stopping);
        new Thread(() => EndWithService(input, session)) { IsBackground = true, Name = "takt-plugin-life" }.Start();
        try
        {
            return session.RunAsync(pipe, token).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or InvalidDataException)
        {
            stderr.Write($"takt plugin-host: {e.Message}\n");
            return 1;
        }
    }

    /// <summary>
    /// Detaches the OS <c>STD_INPUT_HANDLE</c> from the liveness pipe so child processes spawned with
    /// <c>RedirectStandardInput = false</c> inherit <c>NUL</c> instead of the pipe that <c>takt-plugin-life</c>
    /// is synchronously reading (which otherwise deadlocks in <c>npfs.sys</c> on Windows).
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void DetachOsStdin()
    {
        var orig = Native.GetStdHandle(StdInputHandle);
        if (orig != 0 && orig != -1)
        {
            Native.SetHandleInformation(orig, HandleFlagInherit, 0);
        }

        var nul = Native.CreateFileW("NUL", GenericRead, FileShareReadWrite, 0, OpenExisting, 0, 0);
        if (nul != 0 && nul != -1)
        {
            Native.SetHandleInformation(nul, HandleFlagInherit, HandleFlagInherit);
            Native.SetStdHandle(StdInputHandle, nul);
        }
    }

    [SupportedOSPlatform("windows")]
    private static class Native
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern nint GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetStdHandle(int nStdHandle, nint hHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetHandleInformation(nint hObject, uint dwMask, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern nint CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            nint lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            nint hTemplateFile);
    }

    private static void EndWithService(StreamReader input, Session session)
    {
        try
        {
            while (input.Read() >= 0)
            {
            }
        }
        catch (IOException)
        {
        }

        session.End();
    }

    private sealed class Session(CancellationTokenSource stopping)
    {
        private readonly Lock _gate = new();
        private IAppPlugin? _plugin;
        private TabServer? _tab;
        private volatile AgentTools? _tools;
        private volatile PluginChecks? _checks;
        private volatile CliHostHandler? _cli;
        private Task? _stop;

        public async Task<int> RunAsync(string pipe, string token)
        {
            using var stream = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await stream.ConnectAsync(Connect, CancellationToken.None).ConfigureAwait(false);
            using var lines = new JsonLines(stream);
            await lines.WriteAsync(new JsonObject { ["token"] = token }).ConfigureAwait(false);
            var setup = await lines.ReadAsync().ConfigureAwait(false) ?? throw new IOException("the service closed the channel");
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            PluginConnection? connection = null;
            var ready = new TaskCompletionSource<PluginConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (connection = new PluginConnection(lines, async (method, args, cancellation) =>
            {
                switch (method)
                {
                    case "ping":
                        return null;
                    case "start":
                        return await StartAsync(setup, await ready.Task.ConfigureAwait(false)).ConfigureAwait(false);
                    case "tool" when _tools is { } tools:
                        return PluginJson.Of(await tools.CallAsync(PluginJson.To<ToolCall>(args["call"]),
                            TimeSpan.FromMilliseconds(JsonRead.Int(args["limit_ms"]) ?? 0)).ConfigureAwait(false));
                    case "check" when _checks is { } checks:
                        return PluginJson.Of(await checks.CallAsync(PluginJson.To<CheckCall>(args["call"]),
                            TimeSpan.FromMilliseconds(JsonRead.Int(args["limit_ms"]) ?? 0)).ConfigureAwait(false));
                    case var cliMethod when cliMethod.StartsWith("cli.", StringComparison.Ordinal) && _cli is { } cli:
                        return await cli.DispatchAsync(cliMethod, args, cancellation).ConfigureAwait(false);
                    case "stop":
                        await StopAsync(cancellation).ConfigureAwait(false);
                        stopped.TrySetResult();
                        return null;
                    default:
                        throw new PluginCallException(PluginCallException.Failed, $"unknown method: {method}");
                }
            }))
            {
                ready.SetResult(connection);
                await connection.Completion.ConfigureAwait(false);
            }

            if (!stopped.Task.IsCompleted)
            {
                End(); // the service is gone
            }

            return 0;
        }

        /// <summary>
        /// The service is gone: the plugin gets a moment to finish, then the process is killed. Not <c>Exit</c>: a handler of
        /// the plugin could hold it for ever.
        /// </summary>
        public void End()
        {
            try
            {
                StopAsync(CancellationToken.None).Wait(LastWork);
            }
            catch (AggregateException)
            {
                // the plugin failed to stop; the process ends anyway
            }

            _tools?.Kill(); // the stop could not end them when the plugin has taken every thread
            _checks?.Kill();

            using var self = Process.GetCurrentProcess();
            self.Kill();
        }

        /// <summary>→ the port of the page of the plugin, or null.</summary>
        private async Task<int?> StartAsync(JsonObject setup, PluginConnection connection)
        {
            List<string> rights = [.. (setup["rights"] as JsonArray ?? []).Select(r => JsonRead.Str(r))];
            var folder = JsonRead.Str(setup["folder"]);
            var data = JsonRead.Str(setup["data"]);
            var log = new ConsoleLog(Console.Out);
            IAppPlugin plugin;
            AgentTools? tools;
            PluginChecks? checks;
            try
            {
                plugin = PluginLoader.Load(folder, JsonRead.Str(setup["entry"]), rights, PluginRights.App);
                var manifest = PluginManifest.Read(folder);
                tools = rights.Contains(PluginRights.AgentsTools) ? new AgentTools(manifest.Tools, folder, data, log, stopping.Token) : null;
                checks = rights.Contains(PluginRights.Agents) ? new PluginChecks(manifest.Checks, folder, data, log, stopping.Token) : null;
            }
            catch (Exception e) when (e is PluginLoadException or AiflowError)
            {
                throw new PluginCallException(PluginCallException.Load, e.Message);
            }

            var tab = rights.Contains(PluginRights.Tab) ? new TabHandler() : null;
            var cli = rights.Contains(PluginRights.Cli) ? new CliHostHandler() : null;
            var context = new PluginContext(JsonRead.Str(setup["id"]), JsonRead.Str(setup["version"]), JsonRead.Str(setup["language"]),
                data, log, rights, right => right switch
                {
                    PluginRights.Tab => tab!,
                    PluginRights.AgentsTools => tools!,
                    PluginRights.Cli => cli!,
                    _ => PluginApis.Client(right, connection.CallAsync, checks),
                });
            lock (_gate)
            {
                _plugin = plugin;
            }

            try
            {
                await plugin.StartAsync(context, stopping.Token).ConfigureAwait(false);
                tools?.Started();
                checks?.Started();
                cli?.Started();
                (_tools, _checks, _cli) = (tools, checks, cli);
                if (tab is not null)
                {
                    _tab = await TabServer.StartAsync(folder, JsonRead.Str(setup["tab_token"]), tab, log, stopping.Token).ConfigureAwait(false);
                }

                return _tab?.Port;
            }
            catch (PluginLoadException e)
            {
                throw new PluginCallException(PluginCallException.Load, e.Message); // a tool or a check without a method: the next start gives the same
            }
#pragma warning disable CA1031 // whatever the plugin or its page throws is the reason of the failed start
            catch (Exception e)
#pragma warning restore CA1031
            {
                Console.Error.WriteLine(e);
                throw new PluginCallException(PluginCallException.Failed, PluginLoadException.TextOf(e));
            }
        }

        // one stop for the call of the service and for the end of the service
        private Task StopAsync(CancellationToken cancellation)
        {
            lock (_gate)
            {
                return _stop ??= Task.Run(async () =>
                {
                    await stopping.CancelAsync().ConfigureAwait(false);
                    try
                    {
                        // no request comes to a plugin that has stopped
                        await (_tab?.DisposeAsync() ?? ValueTask.CompletedTask).ConfigureAwait(false);
                    }
                    finally
                    {
                        await (_plugin?.StopAsync(cancellation) ?? Task.CompletedTask).ConfigureAwait(false);
                    }
                }, CancellationToken.None);
            }
        }
    }
}
