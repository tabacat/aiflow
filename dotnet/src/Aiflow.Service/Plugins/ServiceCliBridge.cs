using System.Text.Json.Nodes;
using Aiflow.Core.CliTools;

namespace Aiflow.Service.Plugins;

/// <summary><see cref="ICliPluginBridge"/> implementation inside <c>Aiflow.Service</c>, routing to <see cref="AppPlugins"/>.</summary>
public sealed class ServiceCliBridge(AppPlugins plugins) : ICliPluginBridge
{
    public Task<JsonObject?> CallAsync(string pluginId, string method, JsonObject? payload = null, CancellationToken ct = default) =>
        plugins.CallCliAsync(pluginId, method, payload, ct);
}
