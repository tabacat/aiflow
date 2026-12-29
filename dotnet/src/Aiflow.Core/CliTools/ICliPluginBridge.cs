using System.Text.Json.Nodes;

namespace Aiflow.Core.CliTools;

/// <summary>
/// Bridge from <c>Aiflow.Core</c>, <c>Aiflow.Tools</c>, and <c>Aiflow.Queue</c> to CLI plugins running in
/// <c>Aiflow.Service</c> (or via <c>ServiceChannel</c> / short-lived <c>aiflow plugin-host</c> fallback when the
/// service is stopped). Keeps lower layers free of any reference to <c>Aiflow.Service</c>.
/// </summary>
public interface ICliPluginBridge
{
    /// <summary>The registry of installed CLI plugins backing this bridge.</summary>
    CliRegistry Registry { get; }

    /// <summary>
    /// Invokes a <c>cli.*</c> RPC method on the plugin that owns <paramref name="cliId"/>.
    /// Returns the JSON result object (or null for void/absent responses).
    /// Throws <see cref="AiflowError"/> if the CLI plugin is missing, disabled, or failed.
    /// </summary>
    Task<JsonObject?> CallAsync(string cliId, string method, JsonObject args, CancellationToken cancellationToken = default);
}

/// <summary>Ambient access point for the active <see cref="ICliPluginBridge"/>.</summary>
public static class CliBridge
{
    /// <summary>Active bridge wired by <c>ServiceHost</c> or standalone CLI startup; null in pure unit tests.</summary>
    public static ICliPluginBridge? Current { get; set; }

    /// <summary>Invokes a <c>cli.*</c> RPC method asynchronously via <see cref="Current"/>.</summary>
    public static Task<JsonObject?> CallAsync(string cliId, string method, JsonObject args, CancellationToken cancellationToken = default)
    {
        if (Current is not { } bridge)
        {
            throw new AiflowError(CliRegistry.MissingPluginError(cliId));
        }

        return bridge.CallAsync(cliId, method, args, cancellationToken);
    }

    /// <summary>Synchronous wrapper over <see cref="CallAsync"/> for legacy synchronous call sites.</summary>
    public static JsonObject? Call(string cliId, string method, JsonObject args) =>
        CallAsync(cliId, method, args).GetAwaiter().GetResult();
}
