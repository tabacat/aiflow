using Aiflow.Core.CliTools;

namespace Aiflow.Core;

/// <summary>
/// The subscriptions whose use aiflow knows: their usage windows, and which of them a turn of an agent spends.
/// Supplied by enabled CLI plugins that declare <c>cli.limits</c>.
/// </summary>
public static class Subscriptions
{
    /// <summary>A subscription: its id in the limits, the name for a user and its window ids in display order.</summary>
    public sealed record Subscription(string Id, string Name, IReadOnlyList<string> Windows, CliLimitsPollSetting? PollSetting = null);

    /// <summary>Built-in subscriptions (empty — all providers come from CLI plugins).</summary>
    public static readonly IReadOnlyList<Subscription> All = [];

    /// <summary>Enabled CLI plugins that declare <c>cli.limits</c>.</summary>
    public static IReadOnlyList<Subscription> AllProviders(CliRegistry? registry = null)
    {
        var reg = registry ?? CliRegistry.Current;
        var byId = new OrderedDictionary<string, Subscription>(StringComparer.Ordinal);
        foreach (var s in All)
        {
            byId[s.Id] = s;
        }

        foreach (var d in reg.Enabled)
        {
            if (d.Limits is { } lim)
            {
                byId[lim.Provider] = new Subscription(lim.Provider, lim.Name, lim.Windows, lim.PollSetting);
                foreach (var extra in lim.ExtraProviders ?? [])
                {
                    byId[extra.Provider] = new Subscription(extra.Provider, extra.Name, extra.Windows);
                }
            }
        }

        return [.. byId.Values];
    }

    /// <summary>The subscription with this id, or null.</summary>
    public static Subscription? Find(string? id) => AllProviders().FirstOrDefault(s => s.Id == id);

    /// <summary>The name for a user; an unknown id is its own name.</summary>
    public static string Name(string id) => Find(id)?.Name ?? id;

    /// <summary>
    /// The subscription a turn of <paramref name="tool"/> on <paramref name="model"/> spends; null: none that aiflow
    /// knows.
    /// </summary>
    public static string? Of(string? tool, string? model, bool goKey)
    {
        if (CliRegistry.Current.Find(tool) is not { Limits: { } lim } descriptor)
        {
            return null;
        }

        var raw = model?.Trim();
        if (raw is { Length: > 0 } && lim.ExtraProviders is { Count: > 0 })
        {
            foreach (var extra in lim.ExtraProviders)
            {
                if (extra.ModelPrefixes.Any(p => raw.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                {
                    return extra.Provider;
                }
            }
        }

        var effective = raw is { Length: > 0 }
            && (lim.RequiresKeyFile is null || descriptor.Capabilities.ModelFormat == "alias" || !Models.IsClaudeModel(raw))
            ? raw
            : null;
        if (lim.ModelPrefixes is { Count: > 0 })
        {
            if (effective is null)
            {
                return lim.RequiresKeyFile is { Length: > 0 } ? (goKey ? lim.Provider : null) : lim.Provider;
            }

            return lim.ModelPrefixes.Any(p => effective.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                ? lim.Provider
                : null;
        }

        if (lim.RequiresKeyFile is { Length: > 0 } && !goKey)
        {
            return null;
        }

        return lim.Provider;
    }
}
