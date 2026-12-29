using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.PluginHost;
using Aiflow.Tools.Sessions;

namespace Aiflow;

/// <summary>
/// <see cref="ICliPluginBridge"/> for CLI commands outside <c>ServiceHost</c>. First routes <c>cli_call</c> to the
/// running service over <see cref="ServiceInstance.Send"/>; when the service is stopped, spawns a short-lived
/// <c>aiflow plugin-host</c> process for the requested CLI plugin and executes the single RPC call.
/// </summary>
public sealed class CliChannelBridge(
    string? home = null,
    Func<string, JsonObject, TimeSpan?, JsonObject?>? sendToService = null,
    Func<IReadOnlyList<string>?>? aiflowCommand = null)
    : ICliPluginBridge
{
    private readonly string? _home = home;
    private readonly Func<string, JsonObject, TimeSpan?, JsonObject?> _send = sendToService ?? ServiceInstance.Send;
    private readonly Func<IReadOnlyList<string>?> _aiflow = aiflowCommand ?? AiflowExe.Command;

    public async Task<JsonObject?> CallAsync(string pluginId, string method, JsonObject? payload = null, CancellationToken ct = default)
    {
        var resolvedHome = _home ?? AiflowPaths.Home();
        var request = new JsonObject
        {
            ["cmd"] = "cli_call",
            ["plugin_id"] = pluginId,
            ["method"] = method,
        };
        if (payload is not null)
        {
            request["payload"] = payload.DeepClone();
        }

        var reply = _send(resolvedHome, request, TimeSpan.FromSeconds(30));
        if (reply is not null)
        {
            return ServiceInstance.Ok(reply) ? reply["result"] as JsonObject : null;
        }

        // Service is stopped or unreachable: fall back to a short-lived plugin-host process.
        return await CallShortLivedHostAsync(resolvedHome, pluginId, method, payload, ct).ConfigureAwait(false);
    }

    private async Task<JsonObject?> CallShortLivedHostAsync(
        string resolvedHome,
        string pluginId,
        string method,
        JsonObject? payload,
        CancellationToken ct)
    {
        var reg = CliRegistry.Current.All.Count > 0 ? CliRegistry.Current : CliRegistry.Load(resolvedHome);
        var desc = reg.FindByPlugin(pluginId);
        if (desc is null || !desc.Enabled || string.IsNullOrEmpty(desc.PluginEntry))
        {
            return null;
        }

        var cmd = _aiflow();
        if (cmd is null || cmd.Count == 0)
        {
            return null;
        }

        var pipe = "aiflow-cli-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var tabToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var dataDir = Path.Combine(resolvedHome, "app-plugins", pluginId, "data");
        Directory.CreateDirectory(dataDir);

        await using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        var info = new ProcessStartInfo(cmd[0])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = dataDir,
        };
        foreach (var arg in cmd.Skip(1))
        {
            info.ArgumentList.Add(arg);
        }

        info.ArgumentList.Add("plugin-host");

        using var process = Process.Start(info);
        if (process is null)
        {
            return null;
        }

        try
        {
            _ = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
            await process.StandardInput.WriteAsync(new JsonObject { ["pipe"] = pipe, ["token"] = token }.ToJsonString() + "\n").ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);

            await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            var lines = new JsonLines(server);
            var given = JsonRead.AsString((await lines.ReadAsync(ct).ConfigureAwait(false))?["token"]) ?? string.Empty;
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(token)))
            {
                return null;
            }

            await lines.WriteAsync(new JsonObject
            {
                ["id"] = desc.PluginId,
                ["version"] = desc.PluginVersion,
                ["folder"] = desc.PluginFolder,
                ["entry"] = desc.PluginEntry,
                ["data"] = dataDir,
                ["language"] = Lang.Current,
                ["rights"] = new JsonArray("cli"),
                ["tab_token"] = tabToken,
            }, ct).ConfigureAwait(false);

            using var connection = new PluginConnection(lines, (_, _, _) => Task.FromResult<JsonNode?>(null));
            await connection.CallAsync("start", [], ct).ConfigureAwait(false);
            var result = await connection.CallAsync(method, payload ?? [], ct).ConfigureAwait(false);
            return result as JsonObject;
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (Exception)
            {
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
