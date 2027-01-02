using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Aiflow.Core.CliTools;

/// <summary>A bilingual text read from a CLI plugin manifest, resolved via <see cref="Lang.Current"/>.</summary>
public sealed record CliText(string Ru, string En)
{
    /// <summary>The text in the current UI language.</summary>
    public string Current => Lang.L(Ru, En);

    /// <summary>Reads a string or <c>{ "ru", "en" }</c> object from JSON.</summary>
    public static CliText Read(JsonNode? node, string fallback)
    {
        if (JsonRead.AsString(node) is { } plain)
        {
            var trimmed = plain.Trim();
            return trimmed.Length > 0 ? new CliText(trimmed, trimmed) : new CliText(fallback, fallback);
        }

        if (node is JsonObject obj)
        {
            var ru = JsonRead.AsString(obj["ru"])?.Trim();
            var en = JsonRead.AsString(obj["en"])?.Trim();
            if (ru is { Length: > 0 } && en is { Length: > 0 })
            {
                return new CliText(ru, en);
            }

            var single = ru is { Length: > 0 } ? ru : en is { Length: > 0 } ? en : fallback;
            return new CliText(single, single);
        }

        return new CliText(fallback, fallback);
    }

    /// <summary>Reads an optional bilingual text; returns null when absent or empty.</summary>
    public static CliText? ReadOptional(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        var text = Read(node, string.Empty);
        return text.Ru.Length == 0 && text.En.Length == 0 ? null : text;
    }
}

/// <summary>Capabilities declared under <c>cli.capabilities</c> in a CLI plugin's <c>plugin.json</c>.</summary>
public sealed record CliCapabilities(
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
    bool FixedWindow = true,
    bool UuidThreadId = false,
    bool SkipAgentRules = false);

/// <summary>Co-author identity declared under <c>cli.co_author</c>.</summary>
public sealed record CliCoAuthor(string Name, string Email);

/// <summary>Soft read-guard settings declared under <c>cli.hooks.read_guard</c>.</summary>
public sealed record CliReadGuard(int DefaultBudget, int WorkerBudget, string? ReasonTemplate);

/// <summary>Hook routing declaration under <c>cli.hooks</c>.</summary>
public sealed record CliHooks(
    IReadOnlyList<string> Events,
    bool PluginFlag,
    bool SearchGuard = false,
    bool SubagentGuardBypass = false,
    CliReadGuard? ReadGuard = null,
    string? SearchGuardReason = null);

/// <summary>One harness declared under <c>cli.harnesses</c> (strict opt-in for install/update/MCP flags).</summary>
public sealed record CliHarnessDescriptor(
    string Id,
    CliText NameText,
    CliText DescriptionText,
    string? Assets,
    string? AssetsPath,
    bool PluginInstall,
    bool PluginUpdate,
    bool McpInstall,
    string? InstallCommand)
{
    public string Name => NameText.Current;

    public string Description => DescriptionText.Current;
}

/// <summary>Extra limits provider declared under <c>cli.limits.extra_providers</c>.</summary>
public sealed record CliExtraLimitsDescriptor(
    string Provider,
    CliText NameText,
    IReadOnlyList<string> Windows,
    IReadOnlyList<string> ModelPrefixes)
{
    public string Name => NameText.Current;
}

/// <summary>Optional usage-poll toggle declared under <c>cli.limits.poll_setting</c>.</summary>
public sealed record CliLimitsPollSetting(string Key, CliText LabelText, CliText TextContent)
{
    public string Label => LabelText.Current;

    public string Text => TextContent.Current;
}

/// <summary>Limits provider metadata declared under <c>cli.limits</c>.</summary>
public sealed record CliLimitsDescriptor(
    string Provider,
    CliText NameText,
    CliText? SourceLabelText,
    IReadOnlyList<string> Windows,
    IReadOnlyList<string>? ModelPrefixes = null,
    IReadOnlyList<CliExtraLimitsDescriptor>? ExtraProviders = null,
    string? RequiresKeyFile = null,
    bool PauseOnExhausted = false,
    CliLimitsPollSetting? PollSetting = null)
{
    public string Name => NameText.Current;

    public string? SourceLabel => SourceLabelText?.Current;
}

/// <summary>One choice for a <c>choice</c>-kind CLI plugin setting.</summary>
public sealed record CliSettingChoice(string Value, CliText LabelText)
{
    public string Label => LabelText.Current;
}

/// <summary>One role-scoped project setting declared under <c>cli.settings</c> in a CLI plugin's <c>plugin.json</c>.</summary>
public sealed record CliSettingDescriptor(
    string Key,
    string Kind,
    IReadOnlyList<string> Roles,
    CliText LabelText,
    CliText? HintText,
    JsonNode? Default,
    IReadOnlyList<CliSettingChoice> Choices,
    int? Min = null,
    int? Max = null,
    CliText? UnitText = null,
    CliText? PlaceholderText = null,
    IReadOnlyDictionary<string, string>? LegacyKeys = null)
{
    public string Label => LabelText.Current;

    public string? Hint => HintText?.Current;

    public string? Unit => UnitText?.Current;

    public string? Placeholder => PlaceholderText?.Current;

    /// <summary>Config key for <paramref name="role"/>: the declared legacy top-level key, or <c>cli_&lt;cliId&gt;.&lt;role&gt;_&lt;key&gt;</c>.</summary>
    public string ConfigKey(string cliId, string role) =>
        LegacyKeys is not null && LegacyKeys.TryGetValue(role, out var legacy) ? legacy : $"cli_{cliId}.{role}_{Key}";

    /// <summary>Default value as a new JSON node matching <see cref="Kind"/>.</summary>
    public JsonNode DefaultNode() => Default?.DeepClone() ?? Kind switch
    {
        "bool" => JsonValue.Create(false),
        "number" => JsonValue.Create(Min is > 0 ? Min.Value : Max is < 0 ? Max.Value : 0),
        "choice" when Choices.Count > 0 => JsonValue.Create(Choices.Any(c => c.Value.Length == 0) ? string.Empty : Choices[0].Value),
        _ => JsonValue.Create(string.Empty),
    };
}

/// <summary>Metadata of one installed app plugin that declares the <c>cli</c> right and section.</summary>
public sealed record CliDescriptor(
    string PluginId,
    string PluginVersion,
    string PluginFolder,
    string? PluginEntry,
    bool Enabled,
    string CliId,
    CliText NameText,
    string Abbr,
    bool DefaultOn,
    CliText? InstallHintText,
    CliText? SessionHintText,
    CliCapabilities Capabilities,
    CliCoAuthor? CoAuthor,
    string? Preamble,
    string? PreamblePath,
    CliHooks? Hooks,
    IReadOnlyList<CliHarnessDescriptor> Harnesses,
    CliLimitsDescriptor? Limits,
    IReadOnlyList<CliSettingDescriptor>? Settings = null)
{
    public string Name => NameText.Current;

    public string? InstallHint => InstallHintText?.Current;

    public string? SessionHint => SessionHintText?.Current;
}

/// <summary>
/// Registry of CLI integrations supplied by installed app plugins, parsed directly from
/// <c>&lt;home&gt;/app-plugins/plugins.json</c> and each plugin's <c>plugin.json</c> without depending on
/// <c>Aiflow.PluginHost</c>.
/// </summary>
public sealed partial class CliRegistry
{
    private const int MaxWindow = 10_000_000;
    private const int MaxSettings = 30;
    private const int MaxSettingChoices = 30;

    private static readonly HashSet<string> ValidSettingRoles = new(StringComparer.Ordinal)
    {
        "planner", "designer", "worker", "reviewer", "talk", "coordinator", "goal",
    };

    /// <summary>An empty registry.</summary>
    public static readonly CliRegistry Empty = new([]);

    private static volatile CliRegistry _current = Empty;

    /// <summary>The active registry of the current process (updated by the service or loaded lazily by the CLI).</summary>
    public static CliRegistry Current
    {
        get => _current;
        set => _current = value ?? Empty;
    }

    private readonly Dictionary<string, CliDescriptor> _enabledByCliId;
    private readonly Dictionary<string, CliDescriptor> _anyByCliId;
    private readonly Dictionary<string, CliDescriptor> _byPluginId;
    private readonly Dictionary<string, CliDescriptor> _enabledByHarnessId;
    private readonly Dictionary<string, CliDescriptor> _enabledByLimitsProvider;

    public CliRegistry(IEnumerable<CliDescriptor> descriptors)
    {
        var all = descriptors.ToList();
        All = all;
        Enabled = [.. all.Where(d => d.Enabled)];
        _enabledByCliId = new Dictionary<string, CliDescriptor>(StringComparer.Ordinal);
        _anyByCliId = new Dictionary<string, CliDescriptor>(StringComparer.Ordinal);
        _byPluginId = new Dictionary<string, CliDescriptor>(StringComparer.Ordinal);
        _enabledByHarnessId = new Dictionary<string, CliDescriptor>(StringComparer.Ordinal);
        _enabledByLimitsProvider = new Dictionary<string, CliDescriptor>(StringComparer.Ordinal);

        foreach (var d in all)
        {
            _byPluginId.TryAdd(d.PluginId, d);
            if (d.Enabled)
            {
                _enabledByCliId.TryAdd(d.CliId, d);
                _anyByCliId[d.CliId] = d;
                foreach (var h in d.Harnesses)
                {
                    _enabledByHarnessId.TryAdd(h.Id, d);
                }

                if (d.Limits is { } lim)
                {
                    _enabledByLimitsProvider.TryAdd(lim.Provider, d);
                    foreach (var extra in lim.ExtraProviders ?? [])
                    {
                        _enabledByLimitsProvider.TryAdd(extra.Provider, d);
                    }
                }
            }
            else
            {
                _anyByCliId.TryAdd(d.CliId, d);
            }
        }
    }

    /// <summary>All installed CLI plugins (enabled and disabled).</summary>
    public IReadOnlyList<CliDescriptor> All { get; }

    /// <summary>Enabled CLI plugins only.</summary>
    public IReadOnlyList<CliDescriptor> Enabled { get; }

    /// <summary>Finds an enabled CLI plugin by its <c>cli.id</c>, or null.</summary>
    public CliDescriptor? Find(string? cliId) =>
        cliId is { Length: > 0 } && _enabledByCliId.TryGetValue(cliId, out var d) ? d : null;

    /// <summary>Finds any installed CLI plugin (enabled or disabled) by its <c>cli.id</c>, or null.</summary>
    public CliDescriptor? FindAny(string? cliId) =>
        cliId is { Length: > 0 } && _anyByCliId.TryGetValue(cliId, out var d) ? d : null;

    /// <summary>Finds an installed CLI plugin by its app-plugin id, or null.</summary>
    public CliDescriptor? FindByPlugin(string? pluginId) =>
        pluginId is { Length: > 0 } && _byPluginId.TryGetValue(pluginId, out var d) ? d : null;

    /// <summary>Finds the enabled CLI plugin that owns <paramref name="harnessId"/>, or null.</summary>
    public CliDescriptor? FindHarness(string? harnessId) =>
        harnessId is { Length: > 0 } && _enabledByHarnessId.TryGetValue(harnessId, out var d) ? d : null;

    /// <summary>Finds the enabled CLI plugin that declares limits for <paramref name="providerId"/>, or null.</summary>
    public CliDescriptor? FindLimitsProvider(string? providerId) =>
        providerId is { Length: > 0 } && _enabledByLimitsProvider.TryGetValue(providerId, out var d) ? d : null;

    /// <summary>
    /// Checks whether enabling/installing a plugin with <paramref name="pluginId"/>, <paramref name="cliId"/>, and
    /// <paramref name="harnessIds"/> collides with another enabled plugin in this registry. Returns a localized refusal
    /// message, or null when there is no collision.
    /// </summary>
    public string? FindCollision(string pluginId, string cliId, IEnumerable<string> harnessIds)
    {
        if (_enabledByCliId.TryGetValue(cliId, out var existingCli) && existingCli.PluginId != pluginId)
        {
            return Lang.L(
                $"CLI «{cliId}» уже предоставляется включённым плагином «{existingCli.PluginId}»",
                $"CLI \"{cliId}\" is already provided by enabled plugin \"{existingCli.PluginId}\"");
        }

        foreach (var harnessId in harnessIds)
        {
            if (_enabledByHarnessId.TryGetValue(harnessId, out var existingHarness) && existingHarness.PluginId != pluginId)
            {
                return Lang.L(
                    $"Харнесс «{harnessId}» уже предоставляется включённым плагином «{existingHarness.PluginId}»",
                    $"Harness \"{harnessId}\" is already provided by enabled plugin \"{existingHarness.PluginId}\"");
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the default CLI id when a project role does not set an explicit <c>*_tool</c> value:
    /// 1) global <c>default_tool</c> / <c>default_reviewer_tool</c>;
    /// 2) enabled capable <see cref="CliRegistry"/> plugin respecting <paramref name="toolsConfig"/>
    ///    (<c>default_on</c> desc, <c>id</c> asc);
    /// 3) null (caller reports <see cref="MissingPluginError"/>).
    /// </summary>
    public static string? ResolveDefaultTool(
        JsonObject? globalConfig,
        JsonObject? toolsConfig,
        bool forReviewer = false,
        CliRegistry? registry = null)
    {
        registry ??= Current;
        toolsConfig ??= globalConfig?[GlobalSettings.ToolsKey] as JsonObject;

        var key = forReviewer ? GlobalSettings.DefaultReviewerTool : GlobalSettings.DefaultTool;
        if (JsonRead.AsString(globalConfig?[key]) is { Length: > 0 } configured)
        {
            var trimmed = configured.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        bool ToolAllowed(string id) => toolsConfig is null || CliToolConfig.Enabled(toolsConfig, id) != false;

        var plugin = registry.Enabled
            .Where(d => (forReviewer ? d.Capabilities.Reviews : d.Capabilities.Session) && ToolAllowed(d.CliId))
            .OrderByDescending(d => d.DefaultOn)
            .ThenBy(d => d.CliId, StringComparer.Ordinal)
            .FirstOrDefault();
        return plugin?.CliId;
    }

    /// <summary>Convenience overload reading <c>&lt;home&gt;/config.json</c> for global and tools config.</summary>
    public static string? ResolveDefaultTool(string? home, bool forReviewer = false, CliRegistry? registry = null)
    {
        var global = GlobalSettings.ReadConfig(home);
        return ResolveDefaultTool(global, global[GlobalSettings.ToolsKey] as JsonObject, forReviewer, registry);
    }

    /// <summary>Actionable localized error when a required CLI plugin is missing or disabled.</summary>
    public static string MissingPluginError(string? toolId, bool forReviewer = false)
    {
        if (toolId is { Length: > 0 })
        {
            return Lang.L(
                $"CLI «{toolId}» не установлен или отключён. Установите или включите плагин CLI в Настройках → Инструменты.",
                $"CLI \"{toolId}\" is not installed or is disabled. Install or enable the CLI plugin in Settings → Tools.");
        }

        return forReviewer
            ? Lang.L(
                "Не выбран CLI для ревью: установите и включите плагин CLI с поддержкой ревью в Настройках → Инструменты.",
                "No reviewer CLI is configured: install and enable a review-capable CLI plugin in Settings → Tools.")
            : Lang.L(
                "Не выбран CLI по умолчанию: установите и включите плагин CLI в Настройках → Инструменты.",
                "No default CLI is configured: install and enable a CLI plugin in Settings → Tools.");
    }

    /// <summary>Loads all CLI plugins from <c>&lt;home&gt;/app-plugins/plugins.json</c>.</summary>
    public static CliRegistry Load(string? home = null)
    {
        var root = Path.Combine(home ?? AiflowPaths.Home(), "app-plugins");
        var file = Path.Combine(root, "plugins.json");
        if (!File.Exists(file))
        {
            return Empty;
        }

        JsonObject? doc;
        try
        {
            doc = AiflowJson.Read(file) as JsonObject;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return Empty;
        }

        if (doc?["plugins"] is not JsonObject plugins)
        {
            return Empty;
        }

        var list = new List<CliDescriptor>();
        foreach (var (pluginId, node) in plugins)
        {
            if (node is not JsonObject entry)
            {
                continue;
            }

            var folder = JsonRead.AsString(entry["folder"]);
            if (folder is not { Length: > 0 } || folder is "." or ".." || folder.Contains('/') || folder.Contains('\\'))
            {
                continue;
            }

            var rights = (entry["rights"] as JsonArray ?? []).Select(JsonRead.AsString).OfType<string>().ToList();
            if (!rights.Contains("cli", StringComparer.Ordinal))
            {
                continue;
            }

            var pluginDir = Path.Combine(root, pluginId, "versions", folder);
            var manifestPath = Path.Combine(pluginDir, "plugin.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            try
            {
                if (AiflowJson.Read(manifestPath) is not JsonObject manifest || manifest["cli"] is not JsonObject cliJson)
                {
                    continue;
                }

                var version = JsonRead.AsString(entry["version"]) ?? JsonRead.AsString(manifest["version"]) ?? string.Empty;
                var entryDll = JsonRead.AsString(entry["entry"]) ?? JsonRead.AsString(manifest["entry"]);
                var enabled = entry["enabled"] is JsonValue ev && ev.GetValueKind() == JsonValueKind.True;
                if (ParseDescriptor(pluginId, version, pluginDir, entryDll, enabled, cliJson) is { } desc)
                {
                    list.Add(desc);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // skip unreadable plugin manifest
            }
        }

        return new CliRegistry(list);
    }

    private static CliDescriptor? ParseDescriptor(
        string pluginId,
        string version,
        string pluginDir,
        string? pluginEntry,
        bool enabled,
        JsonObject json)
    {
        var cliId = JsonRead.AsString(json["id"]);
        if (!IsCliId(cliId))
        {
            return null;
        }

        var name = CliText.Read(json["name"], cliId!);
        var abbr = (JsonRead.AsString(json["abbr"]) ?? string.Empty).Trim();
        if (abbr.Length is < 1 or > 3 || abbr.Any(char.IsWhiteSpace))
        {
            return null;
        }

        var defaultOn = ReadFlag(json, "default_on", false);
        var installHint = CliText.ReadOptional(json["install_hint"]);
        var sessionHint = CliText.ReadOptional(json["session_hint"]);
        if (ParseCapabilities(json["capabilities"]) is not { } capabilities)
        {
            return null;
        }

        var coAuthor = ParseCoAuthor(json["co_author"]);
        var preamble = SafeRelativePath(JsonRead.AsString(json["preamble"]));
        var preamblePath = ResolveInside(pluginDir, preamble);
        var hooks = ParseHooks(json["hooks"]);
        var harnesses = ParseHarnesses(json["harnesses"], pluginDir);
        var limits = ParseLimits(json["limits"], cliId!, name);
        var settings = ParseSettings(json["settings"]);

        return new CliDescriptor(
            pluginId,
            version,
            pluginDir,
            pluginEntry,
            enabled,
            cliId!,
            name,
            abbr,
            defaultOn,
            installHint,
            sessionHint,
            capabilities,
            coAuthor,
            preamble,
            preamblePath,
            hooks,
            harnesses,
            limits,
            settings.Count > 0 ? settings : null);
    }

    private static CliCapabilities? ParseCapabilities(JsonNode? node)
    {
        if (node is not JsonObject json)
        {
            return null;
        }

        var session = ReadFlag(json, "session", true);
        var reviews = ReadFlag(json, "reviews", false);
        var reviewMode = JsonRead.AsString(json["review_mode"]) ?? (reviews ? "holder" : "none");
        if (reviewMode is not ("holder" or "oneshot" or "none") || (reviews && reviewMode == "none"))
        {
            return null;
        }

        var steers = ReadFlag(json, "steers_mid_turn", false);
        var compact = ReadFlag(json, "compact", false);
        var rewind = ReadFlag(json, "rewind", false);
        var resumes = ReadFlag(json, "resumes_crashed", false);
        var defaultWindow = ReadInt(json, "default_window", 200_000, 1024, MaxWindow);
        var agentAccess = ParseAgentAccess(json["agent_access"]);
        var efforts = ParseStringList(json["efforts"]);
        var fixedModels = ParseStringList(json["fixed_models"]);
        var modelFormat = JsonRead.AsString(json["model_format"]);
        var fixedWindow = ReadFlag(json, "fixed_window", true);
        var uuidThreadId = ReadFlag(json, "uuid_thread_id", false);
        var skipAgentRules = ReadFlag(json, "skip_agent_rules", false);

        return new CliCapabilities(
            session,
            reviews,
            reviewMode,
            steers,
            compact,
            rewind,
            resumes,
            defaultWindow,
            agentAccess,
            efforts,
            fixedModels,
            modelFormat,
            fixedWindow,
            uuidThreadId,
            skipAgentRules);
    }

    private static IReadOnlyList<string> ParseAgentAccess(JsonNode? node)
    {
        if (node is null)
        {
            return [];
        }

        if (JsonRead.AsString(node) is { } single)
        {
            return single switch
            {
                "read" => ["read"],
                "write" => ["write"],
                "both" => ["read", "write"],
                _ => [],
            };
        }

        if (node is JsonArray arr)
        {
            return [.. arr.Select(JsonRead.AsString).Where(s => s is "read" or "write").OfType<string>().Distinct(StringComparer.Ordinal)];
        }

        return [];
    }

    private static CliCoAuthor? ParseCoAuthor(JsonNode? node)
    {
        if (node is not JsonObject json)
        {
            return null;
        }

        var name = JsonRead.AsString(json["name"])?.Trim();
        var email = JsonRead.AsString(json["email"])?.Trim();
        return name is { Length: > 0 } && email is { Length: > 0 } ? new CliCoAuthor(name, email) : null;
    }

    private static CliHooks? ParseHooks(JsonNode? node)
    {
        if (node is not JsonObject json)
        {
            return null;
        }

        CliReadGuard? readGuard = null;
        if (json["read_guard"] is JsonObject rg)
        {
            var reasonTemplate = JsonRead.AsString(rg["reason_template"])?.Trim();
            if (reasonTemplate is { Length: 0 })
            {
                reasonTemplate = null;
            }

            readGuard = new CliReadGuard(
                ReadInt(rg, "default_budget", 3, 1, 50),
                ReadInt(rg, "worker_budget", 6, 1, 50),
                reasonTemplate);
        }

        var searchGuardReason = JsonRead.AsString(json["search_guard_reason"])?.Trim();
        if (searchGuardReason is { Length: 0 })
        {
            searchGuardReason = null;
        }

        return new CliHooks(
            ParseStringList(json["events"]),
            ReadFlag(json, "plugin_flag", false),
            ReadFlag(json, "search_guard", false),
            ReadFlag(json, "subagent_guard_bypass", false),
            readGuard,
            searchGuardReason);
    }

    private static IReadOnlyList<CliHarnessDescriptor> ParseHarnesses(JsonNode? node, string pluginDir)
    {
        if (node is not JsonArray arr)
        {
            return [];
        }

        var list = new List<CliHarnessDescriptor>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in arr)
        {
            if (item is not JsonObject json)
            {
                continue;
            }

            var id = JsonRead.AsString(json["id"]);
            if (!IsCliId(id) || !seen.Add(id!))
            {
                continue;
            }

            var name = CliText.Read(json["name"], id!);
            var desc = CliText.Read(json["description"], string.Empty);
            var assets = SafeRelativePath(JsonRead.AsString(json["assets"]));
            var assetsPath = ResolveInside(pluginDir, assets);
            var pluginInstall = ReadFlag(json, "plugin_install", false);
            var pluginUpdate = ReadFlag(json, "plugin_update", false);
            var mcpInstall = ReadFlag(json, "mcp_install", false);
            var installCommand = JsonRead.AsString(json["install_command"])?.Trim();
            if (installCommand is { Length: 0 })
            {
                installCommand = null;
            }

            list.Add(new CliHarnessDescriptor(
                id!,
                name,
                desc,
                assets,
                assetsPath,
                pluginInstall,
                pluginUpdate,
                mcpInstall,
                installCommand));
        }

        return list;
    }

    private static CliLimitsDescriptor? ParseLimits(JsonNode? node, string cliId, CliText cliName)
    {
        if (node is not JsonObject json)
        {
            return null;
        }

        var provider = JsonRead.AsString(json["provider"]) ?? cliId;
        if (!IsProviderId(provider))
        {
            return null;
        }

        var name = json["name"] is not null ? CliText.Read(json["name"], provider) : cliName;
        var sourceLabel = CliText.ReadOptional(json["source_label"]);
        var windows = ParseStringList(json["windows"]);
        var modelPrefixes = ParseStringList(json["model_prefixes"]);
        var extraProviders = ParseExtraLimits(json["extra_providers"], provider);
        var requiresKeyFile = SafeRelativePath(JsonRead.AsString(json["requires_key_file"]));
        var pauseOnExhausted = ReadFlag(json, "pause_on_exhausted", false);
        var pollSetting = ParseLimitsPollSetting(json["poll_setting"]);
        return new CliLimitsDescriptor(
            provider,
            name,
            sourceLabel,
            windows,
            modelPrefixes.Count > 0 ? modelPrefixes : null,
            extraProviders.Count > 0 ? extraProviders : null,
            requiresKeyFile,
            pauseOnExhausted,
            pollSetting);
    }

    private static CliLimitsPollSetting? ParseLimitsPollSetting(JsonNode? node)
    {
        if (node is not JsonObject json)
        {
            return null;
        }

        var key = JsonRead.AsString(json["key"]);
        if (key is null || !SettingKeyText().IsMatch(key))
        {
            return null;
        }

        var label = CliText.ReadOptional(json["label"]);
        var text = CliText.ReadOptional(json["text"]);
        return label is not null && text is not null ? new CliLimitsPollSetting(key, label, text) : null;
    }

    private static IReadOnlyList<CliExtraLimitsDescriptor> ParseExtraLimits(JsonNode? node, string primaryProvider)
    {
        if (node is not JsonArray arr)
        {
            return [];
        }

        var list = new List<CliExtraLimitsDescriptor>(arr.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal) { primaryProvider };
        foreach (var item in arr)
        {
            if (item is not JsonObject json)
            {
                continue;
            }

            var provider = JsonRead.AsString(json["provider"]);
            if (!IsProviderId(provider) || !seen.Add(provider!))
            {
                continue;
            }

            var name = CliText.Read(json["name"], provider!);
            var windows = ParseStringList(json["windows"]);
            var prefixes = ParseStringList(json["model_prefixes"]);
            list.Add(new CliExtraLimitsDescriptor(provider!, name, windows, prefixes));
        }

        return list;
    }

    private static IReadOnlyList<CliSettingDescriptor> ParseSettings(JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count > MaxSettings)
        {
            return [];
        }

        var list = new List<CliSettingDescriptor>(arr.Count);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenLegacy = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in arr)
        {
            if (item is not JsonObject json)
            {
                continue;
            }

            var key = JsonRead.AsString(json["key"]);
            if (key is null || !SettingKeyText().IsMatch(key) || !seenKeys.Add(key))
            {
                continue;
            }

            var kind = JsonRead.AsString(json["kind"]);
            if (kind is not ("choice" or "bool" or "number" or "text"))
            {
                continue;
            }

            var roles = ParseSettingRoles(json["roles"]);
            if (roles.Count == 0)
            {
                continue;
            }

            var label = CliText.ReadOptional(json["label"]);
            if (label is null)
            {
                continue;
            }

            var hint = CliText.ReadOptional(json["hint"]);
            var choices = ParseSettingChoices(json["choices"], kind);
            if (kind == "choice" && choices.Count == 0)
            {
                continue;
            }

            int? min = null;
            int? max = null;
            CliText? unit = null;
            CliText? placeholder = null;
            if (kind == "number")
            {
                if (json["min"] is JsonValue minVal && minVal.GetValueKind() == JsonValueKind.Number && minVal.TryGetValue(out int minInt))
                {
                    min = minInt;
                }

                if (json["max"] is JsonValue maxVal && maxVal.GetValueKind() == JsonValueKind.Number && maxVal.TryGetValue(out int maxInt))
                {
                    max = maxInt;
                }

                if (min is not null && max is not null && min > max)
                {
                    continue;
                }

                unit = CliText.ReadOptional(json["unit"]);
            }
            else if (kind == "text")
            {
                placeholder = CliText.ReadOptional(json["placeholder"]);
            }

            if (ParseSettingDefault(json["default"], kind, choices, min, max) is not { } defaultValue)
            {
                continue;
            }

            var legacyKeys = ParseLegacyKeys(json["legacy_keys"], roles, seenLegacy);
            list.Add(new CliSettingDescriptor(key, kind, roles, label, hint, defaultValue, choices, min, max, unit, placeholder, legacyKeys));
        }

        return list;
    }

    private static IReadOnlyList<string> ParseSettingRoles(JsonNode? node)
    {
        if (node is not JsonArray arr)
        {
            return [];
        }

        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            var role = JsonRead.AsString(item);
            if (role is not null && ValidSettingRoles.Contains(role) && !list.Contains(role, StringComparer.Ordinal))
            {
                list.Add(role);
            }
        }

        return list;
    }

    private static IReadOnlyList<CliSettingChoice> ParseSettingChoices(JsonNode? node, string kind)
    {
        if (kind != "choice" || node is not JsonArray arr || arr.Count == 0 || arr.Count > MaxSettingChoices)
        {
            return [];
        }

        var list = new List<CliSettingChoice>(arr.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in arr)
        {
            if (item is not JsonObject obj)
            {
                return [];
            }

            var value = JsonRead.AsString(obj["value"]);
            var label = CliText.ReadOptional(obj["label"]);
            if (value is null || label is null || !seen.Add(value))
            {
                return [];
            }

            list.Add(new CliSettingChoice(value, label));
        }

        return list;
    }

    private static JsonNode? ParseSettingDefault(
        JsonNode? node,
        string kind,
        IReadOnlyList<CliSettingChoice> choices,
        int? min,
        int? max)
    {
        if (node is null)
        {
            return kind switch
            {
                "bool" => JsonValue.Create(false),
                "number" => JsonValue.Create(min is > 0 ? min.Value : max is < 0 ? max.Value : 0),
                "choice" => JsonValue.Create(choices.Any(c => c.Value.Length == 0) ? string.Empty : choices[0].Value),
                _ => JsonValue.Create(string.Empty),
            };
        }

        return kind switch
        {
            "choice" => JsonRead.AsString(node) is { } cs && choices.Any(c => c.Value == cs) ? JsonValue.Create(cs) : null,
            "bool" => node is JsonValue bv && bv.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? JsonValue.Create(bv.GetValue<bool>()) : null,
            "number" => node is JsonValue nv && nv.GetValueKind() == JsonValueKind.Number && nv.TryGetValue(out int n)
                && (min is null || n >= min) && (max is null || n <= max) ? JsonValue.Create(n) : null,
            _ => JsonRead.AsString(node) is { } ts ? JsonValue.Create(ts) : null,
        };
    }

    private static IReadOnlyDictionary<string, string>? ParseLegacyKeys(
        JsonNode? node,
        IReadOnlyList<string> roles,
        HashSet<string> seenLegacy)
    {
        if (node is not JsonObject obj)
        {
            return null;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (role, value) in obj)
        {
            var legacyKey = JsonRead.AsString(value);
            if (!roles.Contains(role, StringComparer.Ordinal) || legacyKey is null || !SettingKeyText().IsMatch(legacyKey) || !seenLegacy.Add(legacyKey))
            {
                continue;
            }

            map[role] = legacyKey;
        }

        return map.Count > 0 ? map : null;
    }

    private static string? SafeRelativePath(string? value)
    {
        var path = value?.Trim();
        return path is { Length: > 0 } && !Path.IsPathRooted(path) && !path.Contains("..", StringComparison.Ordinal) ? path : null;
    }

    private static string? ResolveInside(string folder, string? relative)
    {
        if (relative is null)
        {
            return null;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, relative.Replace('\\', '/'))));
        return full == root || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : null;
    }

    private static IReadOnlyList<string> ParseStringList(JsonNode? node) =>
        node is JsonArray arr
            ? [.. arr.Select(JsonRead.AsString).Where(s => s is { Length: > 0 }).OfType<string>().Distinct(StringComparer.Ordinal)]
            : [];

    private static bool ReadFlag(JsonObject json, string field, bool fallback) => json[field]?.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => fallback,
    };

    private static int ReadInt(JsonObject json, string field, int fallback, int min, int max) =>
        json[field] is JsonValue val && val.GetValueKind() == JsonValueKind.Number && val.TryGetValue(out int n) && n >= min && n <= max
            ? n
            : fallback;

    private static bool IsCliId(string? text) =>
        text is not null
        && CliIdText().IsMatch(text)
        && !text.StartsWith("custom-", StringComparison.Ordinal)
        && text is not ("all" or "default")
        && !DeviceName().IsMatch(text);

    private static bool IsProviderId(string? text) =>
        text is not null
        && ProviderIdText().IsMatch(text)
        && !text.StartsWith("custom-", StringComparison.Ordinal)
        && text is not ("all" or "default")
        && !DeviceName().IsMatch(text);

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,31}\z")]
    private static partial Regex CliIdText();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9_-]{0,31}\z")]
    private static partial Regex ProviderIdText();

    [GeneratedRegex(@"\A(con|prn|aux|nul|com[0-9]|lpt[0-9])\z")]
    private static partial Regex DeviceName();

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,63}\z")]
    private static partial Regex SettingKeyText();
}
