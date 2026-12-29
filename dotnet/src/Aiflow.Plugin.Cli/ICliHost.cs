namespace Aiflow.Plugin.Cli;

/// <summary>
/// Registers the CLI integration of a plugin with aiflow. Requires the right <c>cli</c> (API 1.6).
/// Call <see cref="Register"/> once during <c>IAppPlugin.StartAsync</c>.
/// </summary>
public interface ICliHost
{
    /// <summary>Registers the handler that answers CLI lifecycle, detection, hook, harness, and limit calls.</summary>
    void Register(ICliIntegration integration);
}
