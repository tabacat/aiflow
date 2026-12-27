using System.Text.Json.Nodes;

namespace Aiflow.Server.Panel;

/// <summary>
/// The app plugins for the service panel: the <c>app_plugins</c> field of <c>/api/state</c>. The service registers it; the
/// hub and the one-project panel have no <c>app_plugins</c>.
/// </summary>
public interface IPanelPlugins
{
    /// <summary><c>[{id, name, version, state}]</c> of the installed plugins.</summary>
    JsonArray Plugins();
}
