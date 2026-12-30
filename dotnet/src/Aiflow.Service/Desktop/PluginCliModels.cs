using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;

namespace Aiflow.Service.Desktop;

/// <summary>
/// Per-folder cached model list for a CLI plugin, queried via <c>cli.models</c> (API 1.8, passing <c>work_folder</c>)
/// with a 600 s TTL and a 95 s RPC timeout.
/// </summary>
public sealed class PluginCliModels(string toolId, string root, ServiceSeams seams, ICliPluginBridge? bridge = null)
{
    /// <summary>How long a cached model list stays fresh.</summary>
    public const double TtlSeconds = 600;

    /// <summary>Timeout for the <c>cli.models</c> plugin RPC call (must be >= 90 s).</summary>
    public const double CallTimeoutSeconds = 95;

    private readonly Lock _gate = new();
    private List<string> _items = [];
    private string _error = string.Empty;
    private DateTimeOffset? _at;

    /// <summary>The CLI id this cache queries.</summary>
    public string ToolId { get; } = toolId;

    /// <summary>The cached result without calling the plugin; <c>Fresh</c> is true when the cache is valid or the plugin is absent.</summary>
    public (List<string> Items, string Error, bool Fresh) Last()
    {
        if (CliRegistry.Current.Find(ToolId) is null || (bridge ?? CliBridge.Current) is null)
        {
            return ([], string.Empty, true);
        }

        lock (_gate)
        {
            var fresh = _at is { } at && (seams.Clock.GetUtcNow() - at).TotalSeconds < TtlSeconds;
            return ([.. _items], _error, fresh);
        }
    }

    /// <summary>
    /// Returns the cached models when fresh (unless <paramref name="refresh"/> is true), otherwise calls
    /// <c>cli.models</c> on the plugin with <c>work_folder</c>. Returns an empty list and empty error when the plugin or
    /// bridge is not available.
    /// </summary>
    public (List<string> Items, string Error) Get(bool refresh = false)
    {
        var descriptor = CliRegistry.Current.Find(ToolId);
        var activeBridge = bridge ?? CliBridge.Current;
        if (descriptor is null || activeBridge is null)
        {
            return ([], string.Empty);
        }

        var now = seams.Clock.GetUtcNow();
        if (!refresh)
        {
            lock (_gate)
            {
                if (_at is { } at && (now - at).TotalSeconds < TtlSeconds)
                {
                    return ([.. _items], _error);
                }
            }
        }

        List<string> items = [];
        var error = string.Empty;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(CallTimeoutSeconds));
            var res = activeBridge.CallAsync(descriptor.PluginId, "cli.models", new JsonObject
            {
                ["work_folder"] = root,
                ["refresh"] = refresh,
            }, cts.Token).GetAwaiter().GetResult();

            if (res?["models"] is JsonArray arr)
            {
                foreach (var node in arr)
                {
                    var model = (node is JsonObject obj ? JsonRead.AsString(obj["id"]) : JsonRead.AsString(node))?.Trim();
                    if (model is { Length: > 0 })
                    {
                        items.Add(model);
                    }
                }
            }

            error = JsonRead.AsString(res?["error"]) ?? string.Empty;
        }
        catch (Exception e)
        {
            error = e.Message;
        }

        lock (_gate)
        {
            _items = items;
            _error = error;
            _at = seams.Clock.GetUtcNow();
            return ([.. _items], _error);
        }
    }
}
