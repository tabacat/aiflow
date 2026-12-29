using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin;
using Aiflow.Plugin.Agents.Tools;

namespace Aiflow.PluginHost;

/// <summary>
/// <c>aiflow --check-plugin &lt;folder&gt;</c>: loads the plugin of an unpacked package in this process with the rights of its
/// <c>plugin.json</c>, starts it, asks for its page when it has a tab, stops it, then makes the check of the install. With
/// <c>--tool &lt;name&gt; [--input &lt;file&gt;]</c> it also calls one tool and prints the answer. For authors and for CI, which
/// runs it in the published single file. The aiflow home is not touched: the API has no projects, tasks and events, and what the
/// plugin queues or shows goes to the output. No agent and no check runs.
/// </summary>
public static class PluginCheck
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    /// <param name="tool">The name of the tool to call, or null.</param>
    /// <param name="input">The file with its arguments; null: <c>{}</c>.</param>
    public static int Run(string folder, TextWriter stdout, TextWriter stderr, string? tool = null, string? input = null)
    {
        var data = Path.Combine(Path.GetTempPath(), $"aiflow-check-plugin-{Guid.NewGuid():N}"); // its own: checks can run side by side in one process
        try
        {
            var manifest = PluginManifest.Read(folder);
            if (manifest.Api.Problem(PluginApi.Current) is { } old)
            {
                throw new AiflowError(old);
            }

            if (PluginRights.App.TooNew(manifest.Api, manifest.Rights).FirstOrDefault() is { } tooNew)
            {
                throw new AiflowError(tooNew);
            }

            if (manifest.FileProblems(folder).FirstOrDefault() is { } missing)
            {
                throw new AiflowError(missing);
            }

            foreach (var agent in manifest.Agents.Where(a => a.RunsOn.All(c => AgentAccess.Refusal(c.Cli, a.Access) is not null)))
            {
                // no refusal: an entry can be for a newer aiflow
                stdout.Write(Lang.L($"[check] агента {agent.Name} этот aiflow не запустит: ", $"[check] this aiflow cannot run the agent {agent.Name}: ")
                    + string.Join("; ", agent.RunsOn.Select(c => $"{c.Cli}: {AgentAccess.Refusal(c.Cli, agent.Access)}")) + "\n");
            }

            var called = tool is null ? null : manifest.Tools.FirstOrDefault(t => t.Name == tool) ?? throw new AiflowError(AgentTools.NoTool(tool));
            var call = new ToolCall { Tool = tool ?? string.Empty, Input = Arguments(input) };

            Directory.CreateDirectory(data);
            var plugin = PluginLoader.Load(folder, manifest.Entry, manifest.Rights, PluginRights.App);
            var log = new ConsoleLog(stdout);
            using var stopping = new CancellationTokenSource();
            var tab = manifest.Rights.Contains(PluginRights.Tab) ? new TabHandler() : null;
            var cli = manifest.Rights.Contains(PluginRights.Cli) ? new CliHostHandler() : null;
            var tools = new AgentTools(manifest.Tools, folder, data, log, stopping.Token);
            var checks = new PluginChecks(manifest.Checks, folder, data, log, stopping.Token);
            var context = new PluginContext(manifest.Id, manifest.Version, Lang.Current, data, log, manifest.Rights, right => right switch
            {
                PluginRights.Tab => tab!,
                PluginRights.AgentsTools => tools,
                PluginRights.Cli => cli!,
                _ => PluginApis.StandIn(right, stdout, manifest, checks),
            });
            Task.Run(() => plugin.StartAsync(context, stopping.Token)).WaitAsync(Limit).GetAwaiter().GetResult();
            ToolResult? answer = null;
            try
            {
                tools.Started();
                checks.Started();
                cli?.Started();
                if (called is not null)
                {
                    answer = Task.Run(() => tools.CallAsync(call, TimeSpan.FromSeconds(called.Timeout))).GetAwaiter().GetResult();
                }

                if (tab is not null)
                {
                    Task.Run(() => RequestPageAsync(folder, manifest, tab, log, stopping.Token)).WaitAsync(Limit).GetAwaiter().GetResult();
                }
            }
            catch
            {
                try
                {
                    Stop(plugin, stopping);
                }
#pragma warning disable CA1031 // the failure of the page or of a tool is the answer, the one of the stop only goes to the log
                catch (Exception e)
#pragma warning restore CA1031
                {
                    log.Error(Lang.L("остановка не удалась", "the stop failed"), e);
                }

                throw;
            }

            Stop(plugin, stopping);

            var findings = PackageInspector.Inspect(folder, manifest, PluginRights.App);
            foreach (var problem in findings.Problems)
            {
                stderr.Write($"plugin: {problem}\n");
            }

            if (answer is { IsError: true })
            {
                stderr.Write($"plugin: {tool}: {answer.Text}\n");
            }
            else if (answer is not null)
            {
                stdout.Write(answer.Text.TrimEnd() + "\n");
            }

            if (findings.Problems.Count > 0 || answer is { IsError: true })
            {
                return 1;
            }

            stdout.Write($"plugin: ok {manifest.Id} {manifest.Version}\n");
            return 0;
        }
#pragma warning disable CA1031 // whatever the plugin throws is what the check is for
        catch (Exception e)
#pragma warning restore CA1031
        {
            stderr.Write($"plugin: {(e is AiflowError ? e.Message : PluginLoadException.TextOf(e))}\n");
            return 1;
        }
        finally
        {
            TryDelete(data);
        }
    }

    private static string Arguments(string? file)
    {
        if (file is null)
        {
            return PluginTool.Arguments(null);
        }

        try
        {
            return AiflowJson.TryParse(File.ReadAllText(file), out var node) && node is JsonObject arguments
                ? PluginTool.Arguments(arguments)
                : throw new AiflowError($"{file}: {Lang.L("это не объект JSON", "it is not a JSON object")}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new AiflowError(e.Message);
        }
    }

    private static void Stop(IAppPlugin plugin, CancellationTokenSource stopping)
    {
        stopping.Cancel();
        Task.Run(() => plugin.StopAsync(CancellationToken.None)).WaitAsync(Limit).GetAwaiter().GetResult();
    }

    /// <summary>Asks the tab server for the page, for the script of aiflow and once for the plugin itself.</summary>
    private static async Task RequestPageAsync(string folder, PluginManifest manifest, TabHandler tab, ConsoleLog log, CancellationToken stopping)
    {
        if (PackageInspector.NoPage(folder, manifest) is { } missing)
        {
            throw new AiflowError(missing);
        }

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        await using var server = await TabServer.StartAsync(folder, token, tab, log, stopping).ConfigureAwait(false);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        foreach (var path in new[] { string.Empty, "aiflow.js", "api/" })
        {
            // the server listens on 127.0.0.1 only: by the name a computer can try IPv6 first and wait
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/{token}/{path}");
            request.Headers.Host = $"localhost:{server.Port}";
            using var answer = await http.SendAsync(request, stopping).ConfigureAwait(false);
            var status = (int)answer.StatusCode;
            if (path == "api/" ? status >= 500 : status != 200)
            {
                var shown = path.Length == 0 ? $"{TabServer.Folder}/{TabServer.Index}" : path;
                throw new AiflowError(Lang.L($"вкладка: {shown} отвечает {status}", $"the tab: {shown} answers {status}"));
            }
        }
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
