using Aiflow.Core.CliTools;

namespace Aiflow.Core;

/// <summary>
/// The subscriptions whose use aiflow knows: their usage windows, and which of them a turn of an agent spends. A new
/// one is a row here, no other code names them.
/// </summary>
public static class Subscriptions
{
    /// <summary>The Claude subscription: every turn of Claude Code.</summary>
    public const string Claude = "claude";

    /// <summary>opencode Go: the turns of OpenCode on a model of <see cref="GoModels"/>.</summary>
    public const string OpencodeGo = "opencode";

    /// <summary>The ChatGPT subscription: every turn of Codex CLI, whatever its model.</summary>
    public const string Codex = "codex";

    /// <summary>The start of the model ids that opencode Go pays for.</summary>
    public const string GoModels = "opencode-go/";

    /// <summary>A subscription: its id in the limits, the name for a user and its window ids in display order.</summary>
    public sealed record Subscription(string Id, string Name, IReadOnlyList<string> Windows);

    /// <summary>All of them, in display order.</summary>
    public static readonly IReadOnlyList<Subscription> All =
    [
        new(Claude, "Claude", ["five_hour", "week"]),
        new(OpencodeGo, "opencode", ["five_hour", "week", "month"]),
        new(Codex, "Codex", ["five_hour", "week"]),
    ];

    /// <summary>Built-in subscriptions merged with enabled CLI plugins that declare <c>cli.limits</c>.</summary>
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
                byId[lim.Provider] = new Subscription(lim.Provider, lim.Name, lim.Windows);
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
    /// knows. OpenCode without a model (or with a Claude Code name, which it replaces with its default) does not say what
    /// it runs on: it counts as opencode Go when the key is set (<paramref name="goKey"/>). Antigravity CLI routes
    /// third-party models (<c>claude*</c>, <c>gpt*</c>, <c>o1*</c>, <c>o3*</c>, <c>o4*</c>, <c>openai/*</c>) to
    /// <see cref="Antigravity3p"/> and Gemini/Orchestrator/default models to <see cref="Antigravity"/>.
    /// </summary>
    public static string? Of(string? tool, string? model, bool goKey)
    {
        if (CliRegistry.Current.Find(tool) is { Limits: { } lim } descriptor)
        {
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

        if (tool == CliCatalog.Claude)
        {
            return Claude;
        }

        if (tool == CliCatalog.Codex)
        {
            return Codex;
        }

        if (tool != CliCatalog.Opencode)
        {
            return null;
        }

        var named = model?.Trim() is { Length: > 0 } m && !Models.IsClaudeModel(m) ? m : null;
        return named is null ? (goKey ? OpencodeGo : null)
            : named.StartsWith(GoModels, StringComparison.OrdinalIgnoreCase) ? OpencodeGo : null;
    }
}
