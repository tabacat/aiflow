namespace Aiflow.Plugin;

/// <summary>The log of a plugin. Text that the plugin writes to the console comes into it too.</summary>
public interface IPluginLog
{
    /// <summary>What the plugin does.</summary>
    void Info(string message);

    /// <summary>Something is wrong, and the plugin goes on.</summary>
    void Warning(string message);

    /// <summary>Something failed.</summary>
    void Error(string message, Exception? exception = null);
}
