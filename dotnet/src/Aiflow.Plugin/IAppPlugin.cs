namespace Aiflow.Plugin;

/// <summary>
/// A plugin of the aiflow app. The entry DLL of a package has exactly one public class with this interface and a public
/// constructor without parameters. It runs in a process of its own.
/// </summary>
public interface IAppPlugin
{
    /// <summary>
    /// Starts the work and returns; the work itself goes on in the background. aiflow waits 60 seconds for it. An exception
    /// is a failed start.
    /// </summary>
    /// <param name="context">What aiflow gives to the plugin, valid until the process ends.</param>
    /// <param name="stopping">Cancelled when the plugin has to stop.</param>
    Task StartAsync(IPluginContext context, CancellationToken stopping);

    /// <summary>Ends the work. After 10 seconds the process is ended without the plugin.</summary>
    Task StopAsync(CancellationToken cancellationToken);
}
