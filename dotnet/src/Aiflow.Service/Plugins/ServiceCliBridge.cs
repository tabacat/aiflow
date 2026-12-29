using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.PluginHost;

namespace Aiflow.Service.Plugins;

/// <summary>RPC channel for <c>cli.*</c> calls to a running CLI plugin process.</summary>
public sealed class CliChannel(PluginConnection connection)
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    public async Task<JsonObject?> CallAsync(string method, JsonObject args, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(DefaultTimeout);
        var node = await connection.CallAsync(method, args, cts.Token).ConfigureAwait(false);
        return node as JsonObject;
    }
}

/// <summary>Implements <see cref="ICliPluginBridge"/> inside <c>ServiceHost</c> via <see cref="AppPlugins"/>.</summary>
public sealed class ServiceCliBridge(AppPlugins plugins) : ICliPluginBridge
{
    public CliRegistry Registry => plugins.CliRegistry;

    public Task<JsonObject?> CallAsync(string cliId, string method, JsonObject args, CancellationToken cancellationToken = default) =>
        plugins.CallCliAsync(cliId, method, args, cancellationToken);
}
