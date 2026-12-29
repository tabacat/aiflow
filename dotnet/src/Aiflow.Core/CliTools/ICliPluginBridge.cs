using System.Text.Json.Nodes;

namespace Aiflow.Core.CliTools;

/// <summary>
/// Process-wide RPC bridge for invoking <c>cli.*</c> methods on a CLI app plugin, implemented in
/// <c>Aiflow.Service</c> (<c>ServiceCliBridge</c>) and in <c>Aiflow</c> (<c>CliChannelBridge</c>).
/// </summary>
public interface ICliPluginBridge
{
    /// <summary>Calls <paramref name="method"/> (e.g. <c>cli.detect</c>) on <paramref name="pluginId"/>.</summary>
    Task<JsonObject?> CallAsync(string pluginId, string method, JsonObject? payload = null, CancellationToken ct = default);
}

/// <summary>Ambient accessor for the active <see cref="ICliPluginBridge"/> of the current process.</summary>
public static class CliBridge
{
    private static volatile ICliPluginBridge? _current;

    /// <summary>The active bridge, or null when no CLI plugin host bridge is wired.</summary>
    public static ICliPluginBridge? Current
    {
        get => _current;
        set => _current = value;
    }

    /// <summary>Synchronous helper with a bounded timeout for non-async callers.</summary>
    public static JsonObject? Call(string pluginId, string method, JsonObject? payload = null, TimeSpan? timeout = null)
    {
        var bridge = _current;
        if (bridge is null)
        {
            return null;
        }

        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(30));
        return bridge.CallAsync(pluginId, method, payload, cts.Token).GetAwaiter().GetResult();
    }
}
