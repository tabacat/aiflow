using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin;
using Aiflow.Plugin.Secrets;
using Aiflow.Plugin.Tab;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>What the plugin gets at its start. <paramref name="secrets"/> and <paramref name="tab"/>: null without the right.</summary>
internal sealed class PluginContext(string id, string version, string language, string dataFolder, IPluginLog log, ISecrets? secrets, ITab? tab)
    : IPluginContext
{
    public string Id => id;

    public string Version => version;

    public string Language => language;

    public string DataFolder => dataFolder;

    public IPluginLog Log => log;

    public T Api<T>()
        where T : class
    {
        if (typeof(T) == typeof(ISecrets))
        {
            return (T)(secrets ?? throw new PluginRightException(PluginRights.Refusal(PluginRights.Secrets)));
        }

        if (typeof(T) == typeof(ITab))
        {
            return (T)(tab ?? throw new PluginRightException(PluginRights.Refusal(PluginRights.Tab)));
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

/// <summary><see cref="ISecrets"/> through the channel: the service keeps the file and checks the right again.</summary>
internal sealed class SecretsClient(Func<string, JsonObject, CancellationToken, Task<JsonNode?>> call) : ISecrets
{
    public async Task<string?> GetAsync(string name, CancellationToken cancellationToken = default) =>
        JsonRead.AsString(await Call("secrets.get", new JsonObject { ["name"] = name }, cancellationToken).ConfigureAwait(false));

    public Task SetAsync(string name, string value, CancellationToken cancellationToken = default) =>
        Call("secrets.set", new JsonObject { ["name"] = name, ["value"] = value }, cancellationToken);

    public Task RemoveAsync(string name, CancellationToken cancellationToken = default) =>
        Call("secrets.remove", new JsonObject { ["name"] = name }, cancellationToken);

    public async Task<IReadOnlyList<string>> NamesAsync(CancellationToken cancellationToken = default) =>
        await Call("secrets.names", [], cancellationToken).ConfigureAwait(false) is JsonArray names
            ? [.. names.Select(n => JsonRead.Str(n))]
            : [];

    private async Task<JsonNode?> Call(string method, JsonObject args, CancellationToken cancellation)
    {
        try
        {
            return await call(method, args, cancellation).ConfigureAwait(false);
        }
        catch (PluginCallException e)
        {
            throw e.Code == PluginCallException.Right ? new PluginRightException(e.Message, e) : new PluginException(e.Message, e);
        }
    }
}

/// <summary>The secrets of <c>--check-plugin</c>: nothing is stored.</summary>
internal sealed class MemorySecrets : ISecrets
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);

    public Task<string?> GetAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(_values.GetValueOrDefault(name));

    public Task SetAsync(string name, string value, CancellationToken cancellationToken = default)
    {
        _values[name] = value;
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string name, CancellationToken cancellationToken = default)
    {
        _values.TryRemove(name, out _);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> NamesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([.. _values.Keys]);
}
