using System.Text.Json;
using System.Text.Json.Nodes;
using static Aiflow.Core.Lang;

namespace Aiflow.Core.CliTools;

/// <summary>One harness declared by a CLI plugin in <c>plugin.json</c>.</summary>
public sealed record CliHarnessDescriptor(
    string Id,
    string NameEn,
    string NameRu,
    string DescriptionEn,
    string DescriptionRu,
    string? AssetsDir)
{
    public string DisplayName(string? lang = null) => (lang ?? Lang.Current) == "ru" && NameRu.Length > 0 ? NameRu : NameEn;
}

/// <summary>Limits provider metadata declared by a CLI plugin in <c>plugin.json</c>.</summary>
public sealed record CliLimitsDescriptor(
    string Provider,
    string NameEn,
    string NameRu,
    string? SourceLabelEn,
    string? SourceLabelRu,
    IReadOnlyList<string> Windows)
{
    public string DisplayName(string? lang = null) => (lang ?? Lang.Current) == "ru" && NameRu.Length > 0 ? NameRu : NameEn;

    public string? SourceLabel(string? lang = null) =>
        (lang ?? Lang.Current) == "ru" && !string.IsNullOrEmpty(SourceLabelRu) ? SourceLabelRu : SourceLabelEn;
}

/// <summary>Metadata for one installed CLI plugin, read from <c>plugin.json</c> without loading plugin code.</summary>
public sealed record CliDescriptor(
    string Id,
    string PluginId,
    string PluginFolder,
    string PluginVersion,
    bool Enabled,
    string NameEn,
    string NameRu,
    string Abbr,
    bool DefaultOn,
    string? InstallHintEn,
    string? InstallHintRu,
    bool Session,
    bool Reviews,
    string ReviewMode,
    bool SteersMidTurn,
    bool Compact,
    bool Rewind,
    bool ResumesCrashed,
    int DefaultWindow,
    IReadOnlyList<string> AgentAccess,
    IReadOnlyList<string> Efforts,
    IReadOnlyList<string> FixedModels,
    string? ModelFormat,
    string? CoAuthorName,
    string? CoAuthorEmail,
    string? PreamblePath,
    IReadOnlyList<string> HookEvents,
    bool HookPluginFlag,
    IReadOnlyList<CliHarnessDescriptor> Harnesses,
    CliLimitsDescriptor? Limits)
{
    public string DisplayName(string? lang = null) => (lang ?? Lang.Current) == "ru" && NameRu.Length > 0 ? NameRu : NameEn;

    public string? InstallHint(string? lang = null) =>
        (lang ?? Lang.Current) == "ru" && !string.IsNullOrEmpty(InstallHintRu) ? InstallHintRu : InstallHintEn;
}

/// <summary>
/// Thread-safe registry of installed CLI plugins. Populated by <c>AppPlugins</c> in the service or read directly from
/// <c>&lt;home&gt;/app-plugins/plugins.json</c> when the service is stopped.
/// </summary>
public sealed class CliRegistry
{
    /// <summary>Ambient registry for the current process; replaced by ServiceHost or CLI startup.</summary>
    public static CliRegistry Current { get; set; } = new();

    private readonly Lock _gate = new();
    private List<CliDescriptor> _all = [];

    public IReadOnlyList<CliDescriptor> All
    {
        get
        {
            lock (_gate)
            {
                return [.. _all];
            }
        }
    }

    public IReadOnlyList<CliDescriptor> Enabled
    {
        get
        {
            lock (_gate)
            {
                return [.. _all.Where(c => c.Enabled)];
            }
        }
    }

    public CliDescriptor? Find(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        lock (_gate)
        {
            return _all.FirstOrDefault(c => c.Id.Equals(id, StringComparison.Ordinal));
        }
    }

    public CliDescriptor? FindEnabled(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        lock (_gate)
        {
            return _all.FirstOrDefault(c => c.Enabled && c.Id.Equals(id, StringComparison.Ordinal));
        }
    }

    public (CliDescriptor Cli, CliHarnessDescriptor Harness)? FindByHarness(string? harnessId)
    {
        if (string.IsNullOrEmpty(harnessId))
        {
            return null;
        }

        lock (_gate)
        {
            foreach (var cli in _all.Where(c => c.Enabled))
            {
                var harness = cli.Harnesses.FirstOrDefault(h => h.Id.Equals(harnessId, StringComparison.Ordinal));
                if (harness is not null)
                {
                    return (cli, harness);
                }
            }

            return null;
        }
    }

    /// <summary>Checks whether enabling <paramref name="candidate"/> would collide with any currently enabled CLI or harness ID.</summary>
    public string? CollisionWith(CliDescriptor candidate)
    {
        lock (_gate)
        {
            foreach (var existing in _all.Where(c => c.Enabled && !c.PluginId.Equals(candidate.PluginId, StringComparison.Ordinal)))
            {
                if (existing.Id.Equals(candidate.Id, StringComparison.Ordinal))
                {
                    return L($"CLI «{candidate.Id}» уже предоставляется плагином {existing.PluginId}",
                        $"CLI \"{candidate.Id}\" is already provided by plugin {existing.PluginId}");
                }

                foreach (var h in candidate.Harnesses)
                {
                    if (existing.Harnesses.Any(eh => eh.Id.Equals(h.Id, StringComparison.Ordinal)))
                    {
                        return L($"харнесс «{h.Id}» уже предоставляется плагином {existing.PluginId}",
                            $"harness \"{h.Id}\" is already provided by plugin {existing.PluginId}");
                    }
                }
            }

            return null;
        }
    }

    /// <summary>Registers a single descriptor, refusing colliding enabled CLI or harness IDs.</summary>
    public void Register(CliDescriptor descriptor)
    {
        lock (_gate)
        {
            if (descriptor.Enabled && CollisionWithUnlocked(descriptor, _all) is { } collision)
            {
                throw new AiflowError(collision);
            }

            _all.RemoveAll(c => c.PluginId.Equals(descriptor.PluginId, StringComparison.Ordinal));
            _all.Add(descriptor);
            _all.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        }
    }

    /// <summary>Atomically replaces all registered CLI descriptors.</summary>
    public void ReplaceAll(IEnumerable<CliDescriptor> descriptors)
    {
        var list = new List<CliDescriptor>();
        foreach (var d in descriptors)
        {
            if (d.Enabled && CollisionWithUnlocked(d, list) is { } collision)
            {
                throw new AiflowError(collision);
            }

            list.Add(d);
        }

        list.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        lock (_gate)
        {
            _all = list;
        }
    }

    /// <summary>
    /// Resolves the default CLI ID when a role or reviewer setting is unset:
    /// global <c>default_tool</c>/<c>default_reviewer_tool</c> -> first enabled capable plugin preferring
    /// <c>default_on: true</c> ordered by <c>cli.id</c> -> null (never a hardcoded ID).
    /// </summary>
    public string? ResolveDefaultTool(JsonObject? globalConfig = null, JsonObject? toolsConfig = null, bool forReviewer = false)
    {
        var key = forReviewer ? "default_reviewer_tool" : "default_tool";
        var configured = JsonRead.AsString(globalConfig?[key]);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var candidates = Enabled
            .Where(c => forReviewer ? c.Reviews : c.Session)
            .Where(c => CliToolConfig.Enabled(toolsConfig ?? [], c.Id) != false)
            .OrderByDescending(c => c.DefaultOn)
            .ThenBy(c => c.Id, StringComparer.Ordinal)
            .ToList();

        return candidates.FirstOrDefault()?.Id;
    }

    /// <summary>Actionable error message when a configured CLI plugin is missing or disabled.</summary>
    public static string MissingPluginError(string cliId) =>
        L($"CLI-плагин «{cliId}» не установлен или выключен. Установите или включите его в Настройки → Инструменты / Плагины.",
            $"CLI plugin \"{cliId}\" is not installed or is disabled. Install or enable it in Settings → Tools / Plugins.");

    /// <summary>
    /// Loads CLI descriptors directly from <c>&lt;home&gt;/app-plugins/plugins.json</c> and each plugin's
    /// <c>plugin.json</c>. Safe to call when the service is stopped.
    /// </summary>
    public static CliRegistry LoadFromDisk(string? home = null)
    {
        var registry = new CliRegistry();
        var root = Path.Combine(home ?? AiflowPaths.Home(), "app-plugins");
        var file = Path.Combine(root, "plugins.json");
        if (!File.Exists(file))
        {
            return registry;
        }

        JsonObject? pluginsDoc;
        try
        {
            pluginsDoc = AiflowJson.Parse(File.ReadAllText(file)) as JsonObject;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or AiflowError)
        {
            return registry;
        }

        if (pluginsDoc?["plugins"] is not JsonObject plugins)
        {
            return registry;
        }

        var loaded = new List<CliDescriptor>();
        foreach (var (pluginId, node) in plugins)
        {
            if (node is not JsonObject item)
            {
                continue;
            }

            var folderName = JsonRead.AsString(item["folder"]);
            var version = JsonRead.AsString(item["version"]) ?? string.Empty;
            var enabled = item["enabled"]?.GetValueKind() != JsonValueKind.False;
            if (string.IsNullOrEmpty(pluginId) || string.IsNullOrEmpty(folderName))
            {
                continue;
            }

            var verDir = Path.Combine(root, pluginId, "versions", folderName);
            var manifestPath = Path.Combine(verDir, "plugin.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            try
            {
                if (ParseDescriptorFromManifest(manifestPath, verDir, pluginId, version, enabled) is { } desc)
                {
                    if (desc.Enabled && CollisionWithUnlocked(desc, loaded) is not null)
                    {
                        continue;
                    }

                    loaded.Add(desc);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or AiflowError)
            {
            }
        }

        registry.ReplaceAll(loaded);
        return registry;
    }

    public static CliDescriptor? ParseDescriptorFromManifest(string manifestPath, string pluginFolder, string pluginId, string version, bool enabled)
    {
        if (AiflowJson.Parse(File.ReadAllText(manifestPath)) is not JsonObject root || root["cli"] is not JsonObject cli)
        {
            return null;
        }

        var id = JsonRead.AsString(cli["id"]);
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        var (nameEn, nameRu) = ReadBilingual(cli["name"], id);
        var abbr = JsonRead.AsString(cli["abbr"]) ?? id[..Math.Min(2, id.Length)].ToUpperInvariant();
        var defaultOn = cli["default_on"]?.GetValueKind() == JsonValueKind.True;
        var (hintEn, hintRu) = cli["install_hint"] is not null ? ReadBilingual(cli["install_hint"], string.Empty) : (null, null);
        if (string.IsNullOrEmpty(hintEn))
        {
            hintEn = null;
        }

        if (string.IsNullOrEmpty(hintRu))
        {
            hintRu = null;
        }

        var caps = cli["capabilities"] as JsonObject ?? [];
        var session = caps["session"]?.GetValueKind() != JsonValueKind.False;
        var reviews = caps["reviews"]?.GetValueKind() == JsonValueKind.True;
        var reviewMode = JsonRead.AsString(caps["review_mode"]) ?? (reviews ? "holder" : "none");
        var steers = caps["steers_mid_turn"]?.GetValueKind() == JsonValueKind.True;
        var compact = caps["compact"]?.GetValueKind() == JsonValueKind.True;
        var rewind = caps["rewind"]?.GetValueKind() == JsonValueKind.True;
        var resumes = caps["resumes_crashed"]?.GetValueKind() == JsonValueKind.True;
        var defaultWindow = (int)(JsonRead.Int(caps["default_window"]) ?? 200_000);
        var agentAccess = ReadAgentAccess(caps["agent_access"]);
        var efforts = ReadStrings(caps["efforts"]);
        var fixedModels = ReadStrings(caps["fixed_models"]);
        var modelFormat = JsonRead.AsString(caps["model_format"]);

        var coAuthor = cli["co_author"] as JsonObject;
        var coAuthorName = JsonRead.AsString(coAuthor?["name"]);
        var coAuthorEmail = JsonRead.AsString(coAuthor?["email"]);

        var preambleRel = JsonRead.AsString(cli["preamble"]);
        var preamblePath = !string.IsNullOrEmpty(preambleRel)
            ? Path.GetFullPath(Path.Combine(pluginFolder, preambleRel.Replace('\\', '/')))
            : null;

        var hooksObj = cli["hooks"] as JsonObject;
        var hookEvents = ReadStrings(hooksObj?["events"]);
        var hookPluginFlag = hooksObj?["plugin_flag"]?.GetValueKind() == JsonValueKind.True;

        var harnesses = new List<CliHarnessDescriptor>();
        if (cli["harnesses"] is JsonArray hArr)
        {
            foreach (var h in hArr.OfType<JsonObject>())
            {
                var hid = JsonRead.AsString(h["id"]);
                if (string.IsNullOrEmpty(hid))
                {
                    continue;
                }

                var (hNameEn, hNameRu) = ReadBilingual(h["name"], hid);
                var (hDescEn, hDescRu) = ReadBilingual(h["description"], string.Empty);
                var assetsRel = JsonRead.AsString(h["assets"]);
                var assetsDir = !string.IsNullOrEmpty(assetsRel)
                    ? Path.GetFullPath(Path.Combine(pluginFolder, assetsRel.Replace('\\', '/')))
                    : null;
                harnesses.Add(new CliHarnessDescriptor(hid, hNameEn, hNameRu, hDescEn, hDescRu, assetsDir));
            }
        }

        CliLimitsDescriptor? limits = null;
        if (cli["limits"] is JsonObject lim)
        {
            var provider = JsonRead.AsString(lim["provider"]) ?? id;
            var (lNameEn, lNameRu) = lim["name"] is not null ? ReadBilingual(lim["name"], provider) : (nameEn, nameRu);
            var (srcEn, srcRu) = lim["source_label"] is not null ? ReadBilingual(lim["source_label"], string.Empty) : (null, null);
            var windows = ReadStrings(lim["windows"]);
            limits = new CliLimitsDescriptor(provider, lNameEn, lNameRu, string.IsNullOrEmpty(srcEn) ? null : srcEn,
                string.IsNullOrEmpty(srcRu) ? null : srcRu, windows);
        }

        return new CliDescriptor(id, pluginId, pluginFolder, version, enabled, nameEn, nameRu, abbr, defaultOn,
            hintEn, hintRu, session, reviews, reviewMode, steers, compact, rewind, resumes, defaultWindow,
            agentAccess, efforts, fixedModels, modelFormat, coAuthorName, coAuthorEmail, preamblePath,
            hookEvents, hookPluginFlag, harnesses, limits);
    }

    private static string? CollisionWithUnlocked(CliDescriptor candidate, List<CliDescriptor> list)
    {
        foreach (var existing in list.Where(c => c.Enabled && !c.PluginId.Equals(candidate.PluginId, StringComparison.Ordinal)))
        {
            if (existing.Id.Equals(candidate.Id, StringComparison.Ordinal))
            {
                return L($"CLI «{candidate.Id}» уже предоставляется плагином {existing.PluginId}",
                    $"CLI \"{candidate.Id}\" is already provided by plugin {existing.PluginId}");
            }

            foreach (var h in candidate.Harnesses)
            {
                if (existing.Harnesses.Any(eh => eh.Id.Equals(h.Id, StringComparison.Ordinal)))
                {
                    return L($"харнесс «{h.Id}» уже предоставляется плагином {existing.PluginId}",
                        $"harness \"{h.Id}\" is already provided by plugin {existing.PluginId}");
                }
            }
        }

        return null;
    }

    private static (string En, string Ru) ReadBilingual(JsonNode? node, string fallback)
    {
        if (JsonRead.AsString(node) is { Length: > 0 } s)
        {
            return (s, s);
        }

        if (node is JsonObject obj)
        {
            var en = JsonRead.AsString(obj["en"]) ?? string.Empty;
            var ru = JsonRead.AsString(obj["ru"]) ?? string.Empty;
            if (en.Length == 0 && ru.Length == 0)
            {
                return (fallback, fallback);
            }

            return (en.Length > 0 ? en : ru, ru.Length > 0 ? ru : en);
        }

        return (fallback, fallback);
    }

    private static IReadOnlyList<string> ReadAgentAccess(JsonNode? node)
    {
        if (JsonRead.AsString(node) is { } s)
        {
            return s switch
            {
                "read" => ["read"],
                "write" => ["write"],
                "both" => ["read", "write"],
                _ => [],
            };
        }

        return ReadStrings(node);
    }

    private static IReadOnlyList<string> ReadStrings(JsonNode? node) =>
        node is JsonArray arr ? [.. arr.Select(JsonRead.AsString).Where(s => !string.IsNullOrEmpty(s))!] : [];
}
