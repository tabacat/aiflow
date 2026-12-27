namespace Aiflow.Plugin.Tab;

/// <summary>
/// The tab of the plugin in the panel (the right <c>tab</c>). Its page is the folder <c>tab/</c> of the package with
/// <c>index.html</c>. What the page asks below <c>api/</c> comes to the handler.
/// </summary>
public interface ITab
{
    /// <summary>
    /// Sets who answers the page; a second call takes the place of the first. Call it in <c>StartAsync</c>: the page opens
    /// after it. Without a handler every request gets "not found". Requests come at the same time from several threads. An
    /// exception is written to the log of the plugin, and the page gets the status 500 without the reason.
    /// </summary>
    /// <param name="handler">The token is cancelled when the page does not wait any more or the plugin has to stop.</param>
    void OnRequest(Func<TabRequest, CancellationToken, Task<TabResponse>> handler);
}
