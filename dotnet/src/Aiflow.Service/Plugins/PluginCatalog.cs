using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Core;
using Aiflow.PluginHost;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>
/// One version of a plugin in a catalog. <paramref name="File"/>: relative to the catalog, an https address or
/// <c>release:&lt;tag&gt;/&lt;asset&gt;</c>; null: the source is the unpacked plugin itself, and <paramref name="Sha256"/> is the
/// hash of its files.
/// </summary>
public sealed record CatalogVersion(string Version, PluginApi Api, string? MinAiflow, string? File, string Sha256)
{
    /// <summary>Why this aiflow does not run the version and which side to update; null: it does.</summary>
    public string? Problem(string aiflow)
    {
        // a pre-release has what its version will have
        if (MinAiflow is not null && !BuildInfo.IsDevVersion(aiflow) && ServiceClient.CompareVersions(BuildInfo.Numeric(aiflow), MinAiflow) < 0)
        {
            return L($"Нужен Takt {MinAiflow} или новее. Обновите Takt.", $"It needs Takt {MinAiflow} or newer. Update Takt.");
        }

        return Api.Problem(PluginApi.Current);
    }
}

/// <summary>A plugin of a catalog, its versions from the newest one.</summary>
public sealed record CatalogPlugin(string Id, PluginText Name, PluginText Description, IReadOnlyList<CatalogVersion> Versions)
{
    /// <summary>The newest version that this aiflow runs, or null.</summary>
    public CatalogVersion? Best(string aiflow) => Versions.FirstOrDefault(v => v.Problem(aiflow) is null);
}

/// <summary>What a source offers. <paramref name="Skipped"/>: the broken entries, each with its reason.</summary>
public sealed partial record PluginCatalog(IReadOnlyList<CatalogPlugin> Plugins, IReadOnlyList<string> Skipped)
{
    public const string FileName = "index.json";

    private const int MaxPlugins = 1000;

    /// <summary>The catalog of the text of <c>index.json</c>. <paramref name="github"/>: the files of releases are allowed.</summary>
    /// <exception cref="AiflowError">It is no catalog.</exception>
    public static PluginCatalog Parse(string text, bool github)
    {
        if (!AiflowJson.TryParse(text, out var node) || node is not JsonObject json || json["plugins"] is not JsonArray entries)
        {
            throw new AiflowError(L($"{FileName}: это не каталог плагинов", $"{FileName}: it is not a catalog of plugins"));
        }

        if (JsonRead.Int(json["schema"]) != 1)
        {
            throw new AiflowError(L($"{FileName}: этот Takt читает только schema 1", $"{FileName}: this Takt reads only schema 1"));
        }

        var plugins = new List<CatalogPlugin>();
        var skipped = new List<string>();
        foreach (var entry in entries.Take(MaxPlugins))
        {
            var id = JsonRead.AsString((entry as JsonObject)?["id"]);
            if (entry is not JsonObject plugin || !PluginManifest.IsId(id))
            {
                skipped.Add(L($"запись {plugins.Count + skipped.Count + 1}: неверный id", $"entry {plugins.Count + skipped.Count + 1}: a wrong id"));
                continue;
            }

            if (plugins.Any(p => p.Id == id))
            {
                skipped.Add(L($"{id}: второй раз в каталоге", $"{id}: twice in the catalog"));
                continue;
            }

            var versions = new List<CatalogVersion>();
            foreach (var item in plugin["versions"] as JsonArray ?? [])
            {
                if (Version(item as JsonObject ?? [], github, out var why) is { } version)
                {
                    versions.Add(version);
                }
                else
                {
                    skipped.Add($"{id}: {why}");
                }
            }

            if (versions.Count == 0)
            {
                skipped.Add(L($"{id}: нет ни одной версии", $"{id}: there is no version"));
                continue;
            }

            versions.Sort((a, b) => ServiceClient.CompareVersions(b.Version, a.Version));
            plugins.Add(new CatalogPlugin(id!, PluginText.Read(plugin["name"], id!), PluginText.Read(plugin["description"], string.Empty), versions));
        }

        return new PluginCatalog(plugins, skipped);
    }

    /// <summary>The path of a package from the folder of its catalog: only down, with <c>/</c>.</summary>
    public static bool IsRelativePath(string file) =>
        file.IndexOfAny(['\\', ':', '?', '#', '%']) < 0 && file.Split('/').All(part => part.Trim() is not ("" or "." or ".."));

    /// <summary><c>release:&lt;tag&gt;/&lt;asset&gt;</c>; a tag can have slashes, an asset cannot.</summary>
    public static bool IsRelease(string file, out string tag, out string asset)
    {
        var match = ReleaseText().Match(file);
        (tag, asset) = (match.Groups[1].Value, match.Groups[2].Value);
        return match.Success;
    }

    private static CatalogVersion? Version(JsonObject item, bool github, out string why)
    {
        var version = JsonRead.AsString(item["version"]);
        var file = JsonRead.AsString(item["file"]) ?? string.Empty;
        var sha = JsonRead.AsString(item["sha256"]) ?? string.Empty;
        var minNode = item["min_takt"] ?? item["min_aiflow"];
        var least = JsonRead.AsString(minNode);
        why = string.Empty;
        if (!PluginManifest.IsVersion(version))
        {
            why = L("неверная version", "a wrong version");
        }
        else if (!PluginApi.TryParse(JsonRead.AsString(item["api"]), out _))
        {
            why = L($"{version}: неверный api", $"{version}: a wrong api");
        }
        else if (minNode is not null && !PluginManifest.IsVersion(least))
        {
            why = L($"{version}: неверный min_takt", $"{version}: a wrong min_takt");
        }
        else if (!ShaText().IsMatch(sha))
        {
            why = L($"{version}: неверный sha256", $"{version}: a wrong sha256");
        }
        else if (!(IsRelease(file, out _, out _) ? github : PluginSource.IsHttps(file) || IsRelativePath(file)))
        {
            why = L($"{version}: неверный file", $"{version}: a wrong file");
        }

        if (why.Length > 0)
        {
            return null;
        }

        PluginApi.TryParse(JsonRead.AsString(item["api"]), out var api);
        return new CatalogVersion(version!, api, least, file, sha.ToLowerInvariant());
    }

    [GeneratedRegex(@"\Arelease:([A-Za-z0-9._+/-]{1,200})/([A-Za-z0-9._+-]{1,200})\z")]
    private static partial Regex ReleaseText();

    [GeneratedRegex(@"\A[0-9A-Fa-f]{64}\z")]
    private static partial Regex ShaText();
}
