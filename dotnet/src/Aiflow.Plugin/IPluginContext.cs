namespace Aiflow.Plugin;

/// <summary>What aiflow gives to a plugin.</summary>
public interface IPluginContext
{
    /// <summary>The id of <c>plugin.json</c>.</summary>
    string Id { get; }

    /// <summary>The version of <c>plugin.json</c>.</summary>
    string Version { get; }

    /// <summary>The language of aiflow at the start of the plugin: <c>ru</c> or <c>en</c>.</summary>
    string Language { get; }

    /// <summary>A folder of the plugin for its files. It stays when the plugin is updated.</summary>
    string DataFolder { get; }

    /// <summary>The log of the plugin; the user opens it in the settings of aiflow.</summary>
    IPluginLog Log { get; }

    /// <summary>
    /// The API of a right, by its interface from the contract of that right (<c>ISecrets</c> of
    /// <c>Aiflow.Plugin.Secrets</c>).
    /// </summary>
    /// <exception cref="PluginRightException">The plugin has no right for it.</exception>
    T Api<T>()
        where T : class;
}
