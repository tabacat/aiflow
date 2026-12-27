using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin.Secrets;

namespace Aiflow.PluginHost;

/// <summary><see cref="ISecrets"/> through the channel: the service keeps the file and checks the right again.</summary>
internal sealed class SecretsClient(PluginCall call) : ISecrets
{
    public async Task<string?> GetAsync(string name, CancellationToken cancellationToken = default) =>
        JsonRead.AsString(await call("secrets.get", new JsonObject { ["name"] = name }, cancellationToken).ConfigureAwait(false));

    public Task SetAsync(string name, string value, CancellationToken cancellationToken = default) =>
        call("secrets.set", new JsonObject { ["name"] = name, ["value"] = value }, cancellationToken);

    public Task RemoveAsync(string name, CancellationToken cancellationToken = default) =>
        call("secrets.remove", new JsonObject { ["name"] = name }, cancellationToken);

    public async Task<IReadOnlyList<string>> NamesAsync(CancellationToken cancellationToken = default) =>
        await call("secrets.names", [], cancellationToken).ConfigureAwait(false) is JsonArray names
            ? [.. names.Select(n => JsonRead.Str(n))]
            : [];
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
