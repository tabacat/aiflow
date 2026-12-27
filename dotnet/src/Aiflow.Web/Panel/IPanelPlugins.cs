using System.Text.Json.Nodes;

namespace Aiflow.Server.Panel;

/// <summary>
/// The app plugins for the service panel: the <c>app_plugins</c> field of <c>/api/state</c>. The service registers it; the
/// hub and the one-project panel have no <c>app_plugins</c>.
/// </summary>
public interface IPanelPlugins
{
    /// <summary>
    /// <c>[{id, name, version, state, tab?}]</c> of the installed plugins. <c>tab: {page?, error?}</c> is there when the user
    /// accepted the right <c>tab</c>: <c>page</c> is the address of the page while the process of the plugin runs, whatever the
    /// state says, and <c>error</c> is why it does not run or starts again.
    /// </summary>
    JsonArray Plugins();
}
