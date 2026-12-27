using Aiflow.Plugin;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>
/// What the plugin gets at its start. <paramref name="api"/> makes the implementation of a right; it is asked only for
/// <paramref name="rights"/>.
/// </summary>
internal sealed class PluginContext(string id, string version, string language, string dataFolder, IPluginLog log,
    IReadOnlyCollection<string> rights, Func<string, object> api) : IPluginContext
{
    public string Id => id;

    public string Version => version;

    public string Language => language;

    public string DataFolder => dataFolder;

    public IPluginLog Log => log;

    public T Api<T>()
        where T : class
    {
        if (PluginApis.RightOf(typeof(T)) is { } right)
        {
            return rights.Contains(right) ? (T)api(right) : throw new PluginRightException(PluginRights.Refusal(right));
        }

        throw new PluginException(L($"в aiflow нет API {typeof(T).FullName}", $"aiflow has no API {typeof(T).FullName}"));
    }
}

/// <summary>The log of the plugin: its lines go to the output of the process, and the service writes that into the log file.</summary>
internal sealed class ConsoleLog(TextWriter output) : IPluginLog
{
    public void Info(string message) => output.WriteLine(message);

    public void Warning(string message) => output.WriteLine("[warning] " + message);

    public void Error(string message, Exception? exception = null) =>
        output.WriteLine("[error] " + message + (exception is null ? string.Empty : Environment.NewLine + exception));
}
