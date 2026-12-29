using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.PluginHost;
using Aiflow.Service.Plugins;

namespace Aiflow;

/// <summary>
/// Standalone CLI bridge for commands invoked outside <c>ServiceHost</c> (<c>tick</c>, <c>review</c>, <c>chat</c>,
/// <c>hook</c>, <c>plugin</c>, <c>status</c>, <c>doctor</c>).
/// Proxies <c>cli.*</c> RPC calls over the warm <c>ServiceChannel</c> pipe when the service is running; otherwise
/// falls back to starting a short-lived <c>aiflow plugin-host</c> process for the requested CLI plugin.
/// </summary>
public sealed class CliChannelBridge(string? home = null, IReadOnlyList<string>? hostCommand = null) : ICliPluginBridge
{
    private readonly string _home = home ?? AiflowPaths.Home();
    private readonly IReadOnlyList<string>? _hostCommand = hostCommand;

    public CliRegistry Registry { get; } = CliRegistry.LoadFromDisk(home ?? AiflowPaths.Home());

    public async Task<JsonObject?> CallAsync(string cliId, string method, JsonObject args, CancellationToken cancellationToken = default)
    {
        var desc = Registry.FindEnabled(cliId) ?? throw new AiflowError(CliRegistry.MissingPluginError(cliId));

        // 1. Try the warm ServiceChannel pipe first
        var request = new JsonObject
        {
            ["cmd"] = "cli_call",
            ["cli"] = cliId,
            ["method"] = method,
            ["args"] = args.DeepClone(),
        };
        if (ServiceInstance.Send(_home, request, TimeSpan.FromSeconds(30)) is { } reply)
        {
            if (ServiceInstance.Ok(reply))
            {
                return reply["result"] as JsonObject;
            }

            throw new AiflowError(JsonRead.AsString(reply["error"]) ?? $"cli_call {method} failed");
        }

        // 2. Service is stopped: fall back to a short-lived aiflow plugin-host for this plugin
        return await CallShortLivedHostAsync(desc, method, args, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonObject?> CallShortLivedHostAsync(CliDescriptor desc, string method, JsonObject args, CancellationToken cancellationToken)
    {
        var store = new PluginStore(_home);
        var installed = store.Read().Find(desc.PluginId)
            ?? throw new AiflowError(CliRegistry.MissingPluginError(desc.Id));
        var command = _hostCommand ?? [Environment.ProcessPath ?? "aiflow", "plugin-host"];
        var launch = new PluginLaunch(command, installed, store.Package(installed), store.Data(installed.Id),
            new PluginApiCalls(installed.Rights, store.Secrets(installed.Id), (_, _, _) => Task.FromResult<JsonNode?>(null)),
            new PluginLog(store.Log(installed.Id)),
            new PluginTimes { Restarts = [] });

        var runner = new PluginRunner(launch, () => { });
        try
        {
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
            while (runner.Cli is null)
            {
                if (runner.State == PluginRunner.Failed)
                {
                    throw new AiflowError(runner.Error);
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw new AiflowError($"plugin {desc.PluginId} did not start in time");
                }

                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }

            return await runner.Cli.CallAsync(method, args, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await runner.StopAsync().ConfigureAwait(false);
        }
    }
}
