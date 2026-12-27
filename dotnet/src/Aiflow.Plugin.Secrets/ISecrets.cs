namespace Aiflow.Plugin.Secrets;

/// <summary>
/// The keys and passwords of the plugin (the right <c>secrets</c>): texts by name in a file that only the user of this
/// computer reads. A plugin sees only its own. A failed call throws <c>PluginException</c>.
/// </summary>
public interface ISecrets
{
    /// <summary>The secret of this name, or null.</summary>
    Task<string?> GetAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Stores a secret: a name up to 200 characters, a value up to 64 thousand.</summary>
    Task SetAsync(string name, string value, CancellationToken cancellationToken = default);

    /// <summary>Removes a secret; nothing happens when there is none.</summary>
    Task RemoveAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>The names of the stored secrets.</summary>
    Task<IReadOnlyList<string>> NamesAsync(CancellationToken cancellationToken = default);
}
