using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Core;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>Capabilities declared in <c>plugin.json</c> under <c>cli.capabilities</c>.</summary>
public sealed record PluginCliCapabilities(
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

/// <summary>Co-author identity declared in <c>plugin.json</c> under <c>cli.co_author</c>.</summary>
public sealed record PluginCliCoAuthor(string Name, string Email);

/// <summary>Soft read-guard settings declared in <c>plugin.json</c> under <c>cli.hooks.read_guard</c>.</summary>
public sealed record PluginCliReadGuard(int DefaultBudget, int WorkerBudget, string? ReasonTemplate);

/// <summary>Hook declaration in <c>plugin.json</c> under <c>cli.hooks</c>.</summary>
public sealed record PluginCliHooks(
    IReadOnlyList<string> Events,
    bool PluginFlag,
    bool SearchGuard = false,
    bool SubagentGuardBypass = false,
    PluginCliReadGuard? ReadGuard = null,
    string? SearchGuardReason = null);

/// <summary>One harness declared in <c>plugin.json</c> under <c>cli.harnesses</c>.</summary>
public sealed record PluginCliHarness(
    string Id,
    PluginText Name,
    PluginText Description,
    string? Assets,
    bool PluginInstall = false,
    bool PluginUpdate = false,
    bool McpInstall = false,
    string? InstallCommand = null);

/// <summary>An extra limits provider declared under <c>cli.limits.extra_providers</c>.</summary>
public sealed record PluginCliExtraLimits(
    string Provider,
    PluginText Name,
    IReadOnlyList<string> Windows,
    IReadOnlyList<string> ModelPrefixes);

/// <summary>Limits provider metadata declared in <c>plugin.json</c> under <c>cli.limits</c>.</summary>
public sealed record PluginCliLimits(
    string Provider,
    PluginText Name,
    PluginText? SourceLabel,
    IReadOnlyList<string> Windows,
    IReadOnlyList<string>? ModelPrefixes = null,
    IReadOnlyList<PluginCliExtraLimits>? ExtraProviders = null,
    string? RequiresKeyFile = null,
    bool PauseOnExhausted = false);

/// <summary>One choice for a <c>choice</c>-kind setting declared under <c>cli.settings</c>.</summary>
public sealed record PluginCliSettingChoice(string Value, PluginText Label);

/// <summary>One role-scoped project setting declared under <c>cli.settings</c> in <c>plugin.json</c> (API 1.9).</summary>
public sealed record PluginCliSetting(
    string Key,
    string Kind,
    IReadOnlyList<string> Roles,
    PluginText Label,
    PluginText? Hint,
    JsonNode? Default,
    IReadOnlyList<PluginCliSettingChoice> Choices,
    int? Min = null,
    int? Max = null,
    PluginText? Unit = null,
    PluginText? Placeholder = null,
    IReadOnlyDictionary<string, string>? LegacyKeys = null);

/// <summary>The <c>cli</c> section of <c>plugin.json</c> (requires right <c>cli</c>, API 1.6).</summary>
public sealed partial record PluginCli(
    string Id,
    PluginText Name,
    string Abbr,
    bool DefaultOn,
    PluginText? InstallHint,
    PluginCliCapabilities Capabilities,
    PluginCliCoAuthor? CoAuthor,
    string? Preamble,
    PluginCliHooks? Hooks,
    IReadOnlyList<PluginCliHarness> Harnesses,
    PluginCliLimits? Limits,
    PluginText? SessionHint = null,
    IReadOnlyList<PluginCliSetting>? Settings = null)
{
    private const int MaxWindow = 10_000_000;
    private const int MaxPreambleBytes = 64 * 1024;
    private const int MaxHarnesses = 10;
    private const int MaxSettings = 30;
    private const int MaxSettingChoices = 30;

    private static readonly HashSet<string> ValidSettingRoles = new(StringComparer.Ordinal)
    {
        "planner", "designer", "worker", "reviewer", "talk", "coordinator", "goal",
    };

    /// <summary>Validates a CLI identifier: 1–32 lowercase alphanumeric/hyphen chars, excluding reserved names.</summary>
    public static bool IsCliId(string? text) =>
        text is not null
        && CliIdText().IsMatch(text)
        && !text.StartsWith("custom-", StringComparison.Ordinal)
        && text is not ("all" or "default")
        && !DeviceName().IsMatch(text);

    /// <summary>Validates a limits provider identifier: 1–32 lowercase alphanumeric/hyphen/underscore chars, excluding reserved names.</summary>
    public static bool IsProviderId(string? text) =>
        text is not null
        && ProviderIdText().IsMatch(text)
        && !text.StartsWith("custom-", StringComparison.Ordinal)
        && text is not ("all" or "default")
        && !DeviceName().IsMatch(text);

    /// <summary>Parses <c>cli</c> from <c>plugin.json</c>.</summary>
    public static PluginCli? Parse(JsonNode? node, IReadOnlyList<string> rights)
    {
        var hasRight = rights.Contains(PluginRights.Cli);
        if (node is null)
        {
            if (hasRight)
            {
                throw Broken(L("есть право «cli», но нет раздела cli", "rights has \"cli\", but cli section is missing"));
            }

            return null;
        }

        if (!hasRight)
        {
            throw Broken(L("есть cli, но нет права «cli» в rights", "there is cli, but rights has no \"cli\""));
        }

        if (node is not JsonObject json)
        {
            throw Broken(L("cli — объект JSON", "cli must be a JSON object"));
        }

        var id = JsonRead.AsString(json["id"]);
        if (!IsCliId(id))
        {
            throw Broken(L("cli.id — от 1 до 32 строчных латинских букв, цифр и дефисов (не custom-*, all, default)",
                "cli.id has 1 to 32 lowercase letters, digits and hyphens (not custom-*, all, default)"));
        }

        var name = PluginText.Read(json["name"], id!);
        var abbr = (JsonRead.AsString(json["abbr"]) ?? string.Empty).Trim();
        if (abbr.Length is < 1 or > 3 || abbr.Any(char.IsWhiteSpace))
        {
            throw Broken(L("cli.abbr — от 1 до 3 символов без пробелов", "cli.abbr must be 1 to 3 non-whitespace characters"));
        }

        var defaultOn = ReadFlag(json, "default_on", false);
        var installHint = json["install_hint"] is not null ? PluginText.Read(json["install_hint"], string.Empty) : null;
        if (installHint is { Main.Length: 0 })
        {
            installHint = null;
        }

        var sessionHint = json["session_hint"] is not null ? PluginText.Read(json["session_hint"], string.Empty) : null;
        if (sessionHint is { Main.Length: 0 })
        {
            sessionHint = null;
        }

        var capabilities = ParseCapabilities(json["capabilities"]);
        var coAuthor = ParseCoAuthor(json["co_author"]);
        var preamble = ParseOptionalPath(json["preamble"], "cli.preamble", ".md");
        var hooks = ParseHooks(json["hooks"]);
        var harnesses = ParseHarnesses(json["harnesses"]);
        var limits = ParseLimits(json["limits"], id!, name);
        var settings = ParseSettings(json["settings"]);

        return new PluginCli(id!, name, abbr, defaultOn, installHint, capabilities, coAuthor, preamble, hooks, harnesses, limits, sessionHint,
            settings.Count > 0 ? settings : null);
    }

    /// <summary>Validates files/directories referenced by <c>cli.preamble</c> and <c>cli.harnesses[].assets</c>.</summary>
    internal IEnumerable<string> FileProblems(string folder)
    {
        if (Preamble is not null)
        {
            string? problem = null;
            try
            {
                var path = PackagePaths.FileOf("cli.preamble", Preamble, folder);
                if (new FileInfo(path).Length > MaxPreambleBytes)
                {
                    problem = L($"cli.preamble: файл больше {MaxPreambleBytes / 1024} КБ: {Preamble}",
                        $"cli.preamble: file exceeds {MaxPreambleBytes / 1024} KB: {Preamble}");
                }
            }
            catch (AiflowError e)
            {
                problem = e.Message;
            }

            if (problem is not null)
            {
                yield return problem;
            }
        }

        foreach (var harness in Harnesses)
        {
            if (harness.Assets is null)
            {
                continue;
            }

            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, harness.Assets.Replace('\\', '/'))));
            if (full != root && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                yield return L($"cli.harnesses.{harness.Id}.assets: путь ведёт из пакета наружу: {harness.Assets}",
                    $"cli.harnesses.{harness.Id}.assets: path leads out of the package: {harness.Assets}");
            }
            else if (!Directory.Exists(full))
            {
                yield return L($"cli.harnesses.{harness.Id}.assets: в пакете нет папки {harness.Assets}",
                    $"cli.harnesses.{harness.Id}.assets: package has no folder {harness.Assets}");
            }
        }
    }

    private static PluginCliCapabilities ParseCapabilities(JsonNode? node)
    {
        if (node is not JsonObject json)
        {
            throw Broken(L("cli.capabilities — обязательный объект", "cli.capabilities is a required object"));
        }

        var session = ReadFlag(json, "session", true);
        var reviews = ReadFlag(json, "reviews", false);
        var reviewMode = JsonRead.AsString(json["review_mode"]) ?? (reviews ? "holder" : "none");
        if (reviewMode is not ("holder" or "oneshot" or "none"))
        {
            throw Broken(L("cli.capabilities.review_mode — holder, oneshot или none",
                "cli.capabilities.review_mode must be holder, oneshot or none"));
        }

        if (reviews && reviewMode == "none")
        {
            throw Broken(L("cli.capabilities: при reviews=true укажите review_mode (holder или oneshot)",
                "cli.capabilities: reviews=true requires review_mode holder or oneshot"));
        }

        var steers = ReadFlag(json, "steers_mid_turn", false);
        var compact = ReadFlag(json, "compact", false);
        var rewind = ReadFlag(json, "rewind", false);
        var resumes = ReadFlag(json, "resumes_crashed", false);
        var defaultWindow = ReadInt(json, "default_window", 200_000, 1024, MaxWindow);
        var agentAccess = ParseAgentAccess(json["agent_access"]);
        var efforts = ParseStringList(json["efforts"], "cli.capabilities.efforts", 20);
        var fixedModels = ParseStringList(json["fixed_models"], "cli.capabilities.fixed_models", 100);
        var modelFormat = JsonRead.AsString(json["model_format"]);
        var fixedWindow = ReadFlag(json, "fixed_window", true, "cli.capabilities.fixed_window");
        var uuidThreadId = ReadFlag(json, "uuid_thread_id", false, "cli.capabilities.uuid_thread_id");
        var skipAgentRules = ReadFlag(json, "skip_agent_rules", false, "cli.capabilities.skip_agent_rules");

        return new PluginCliCapabilities(session, reviews, reviewMode, steers, compact, rewind, resumes, defaultWindow,
            agentAccess, efforts, fixedModels, modelFormat, fixedWindow, uuidThreadId, skipAgentRules);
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
                "none" => [],
                "read" => ["read"],
                "write" => ["write"],
                "both" => ["read", "write"],
                _ => throw Broken(L("cli.capabilities.agent_access — none, read, write, both или список [read, write]",
                    "cli.capabilities.agent_access must be none, read, write, both or a list [read, write]")),
            };
        }

        if (node is JsonArray arr)
        {
            var list = new List<string>();
            foreach (var item in arr)
            {
                var s = JsonRead.AsString(item);
                if (s is not ("read" or "write"))
                {
                    throw Broken(L("cli.capabilities.agent_access — только read и write",
                        "cli.capabilities.agent_access only allows read and write"));
                }

                if (!list.Contains(s, StringComparer.Ordinal))
                {
                    list.Add(s);
                }
            }

            return list;
        }

        throw Broken(L("cli.capabilities.agent_access — строка или список", "cli.capabilities.agent_access must be a string or list"));
    }

    private static PluginCliCoAuthor? ParseCoAuthor(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is not JsonObject json)
        {
            throw Broken(L("cli.co_author — объект {name, email}", "cli.co_author must be an object {name, email}"));
        }

        var name = (JsonRead.AsString(json["name"]) ?? string.Empty).Trim();
        var email = (JsonRead.AsString(json["email"]) ?? string.Empty).Trim();
        if (name.Length == 0 || email.Length == 0)
        {
            throw Broken(L("cli.co_author: нужны name и email", "cli.co_author requires name and email"));
        }

        return new PluginCliCoAuthor(name, email);
    }

    private static PluginCliHooks? ParseHooks(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is not JsonObject json)
        {
            throw Broken(L("cli.hooks — объект", "cli.hooks must be an object"));
        }

        var events = ParseStringList(json["events"], "cli.hooks.events", 50);
        var pluginFlag = ReadFlag(json, "plugin_flag", false, "cli.hooks.plugin_flag");
        var searchGuard = ReadFlag(json, "search_guard", false, "cli.hooks.search_guard");
        var subagentGuardBypass = ReadFlag(json, "subagent_guard_bypass", false, "cli.hooks.subagent_guard_bypass");
        var readGuard = ParseReadGuard(json["read_guard"]);
        var searchGuardReason = JsonRead.AsString(json["search_guard_reason"])?.Trim();
        if (searchGuardReason is { Length: 0 })
        {
            searchGuardReason = null;
        }

        return new PluginCliHooks(events, pluginFlag, searchGuard, subagentGuardBypass, readGuard, searchGuardReason);
    }

    private static PluginCliReadGuard? ParseReadGuard(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is not JsonObject json)
        {
            throw Broken(L("cli.hooks.read_guard — объект", "cli.hooks.read_guard must be an object"));
        }

        var defaultBudget = ReadInt(json, "default_budget", 3, 1, 50, "cli.hooks.read_guard.default_budget");
        var workerBudget = ReadInt(json, "worker_budget", 6, 1, 50, "cli.hooks.read_guard.worker_budget");
        var reasonTemplate = JsonRead.AsString(json["reason_template"])?.Trim();
        if (reasonTemplate is { Length: 0 })
        {
            reasonTemplate = null;
        }

        return new PluginCliReadGuard(defaultBudget, workerBudget, reasonTemplate);
    }

    private static IReadOnlyList<PluginCliHarness> ParseHarnesses(JsonNode? node)
    {
        if (node is null)
        {
            return [];
        }

        if (node is not JsonArray arr || arr.Count > MaxHarnesses)
        {
            throw Broken(L($"cli.harnesses — список не более {MaxHarnesses} объектов",
                $"cli.harnesses must be a list of at most {MaxHarnesses} objects"));
        }

        var list = new List<PluginCliHarness>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in arr)
        {
            if (item is not JsonObject json)
            {
                throw Broken(L("cli.harnesses: элемент должен быть объектом", "cli.harnesses: entry must be an object"));
            }

            var id = JsonRead.AsString(json["id"]);
            if (!IsCliId(id))
            {
                throw Broken(L("cli.harnesses: неверный id", "cli.harnesses: invalid id"));
            }

            if (!seen.Add(id!))
            {
                throw Broken(L($"cli.harnesses: id {id} встречается дважды", $"cli.harnesses: duplicate id {id}"));
            }

            var name = PluginText.Read(json["name"], id!);
            var desc = PluginText.Read(json["description"], string.Empty);
            var assets = ParseOptionalPath(json["assets"], $"cli.harnesses.{id}.assets", null);
            var pluginInstall = ReadFlag(json, "plugin_install", false, $"cli.harnesses.{id}.plugin_install");
            var pluginUpdate = ReadFlag(json, "plugin_update", false, $"cli.harnesses.{id}.plugin_update");
            var mcpInstall = ReadFlag(json, "mcp_install", false, $"cli.harnesses.{id}.mcp_install");
            var installCommand = JsonRead.AsString(json["install_command"])?.Trim();
            if (installCommand is { Length: 0 })
            {
                installCommand = null;
            }

            list.Add(new PluginCliHarness(id!, name, desc, assets, pluginInstall, pluginUpdate, mcpInstall, installCommand));
        }

        return list;
    }

    private static PluginCliLimits? ParseLimits(JsonNode? node, string cliId, PluginText cliName)
    {
        if (node is null)
        {
            return null;
        }

        if (node is not JsonObject json)
        {
            throw Broken(L("cli.limits — объект", "cli.limits must be an object"));
        }

        var provider = JsonRead.AsString(json["provider"]) ?? cliId;
        if (!IsProviderId(provider))
        {
            throw Broken(L("cli.limits.provider — неверный id провайдера", "cli.limits.provider is not a valid provider id"));
        }

        var name = json["name"] is not null ? PluginText.Read(json["name"], provider) : cliName;
        var sourceLabel = json["source_label"] is not null ? PluginText.Read(json["source_label"], string.Empty) : null;
        if (sourceLabel is { Main.Length: 0 })
        {
            sourceLabel = null;
        }

        var windows = ParseStringList(json["windows"], "cli.limits.windows", 10);
        var modelPrefixes = ParseStringList(json["model_prefixes"], "cli.limits.model_prefixes", 30);
        var extraProviders = ParseExtraLimits(json["extra_providers"], provider);
        var requiresKeyFile = ParseOptionalPath(json["requires_key_file"], "cli.limits.requires_key_file", null);
        var pauseOnExhausted = ReadFlag(json, "pause_on_exhausted", false, "cli.limits.pause_on_exhausted");
        return new PluginCliLimits(
            provider,
            name,
            sourceLabel,
            windows,
            modelPrefixes.Count > 0 ? modelPrefixes : null,
            extraProviders.Count > 0 ? extraProviders : null,
            requiresKeyFile,
            pauseOnExhausted);
    }

    private static IReadOnlyList<PluginCliExtraLimits> ParseExtraLimits(JsonNode? node, string primaryProvider)
    {
        if (node is null)
        {
            return [];
        }

        if (node is not JsonArray arr || arr.Count > 10)
        {
            throw Broken(L("cli.limits.extra_providers — список не более 10 объектов",
                "cli.limits.extra_providers must be a list of at most 10 objects"));
        }

        var list = new List<PluginCliExtraLimits>(arr.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal) { primaryProvider };
        foreach (var item in arr)
        {
            if (item is not JsonObject json)
            {
                throw Broken(L("cli.limits.extra_providers: элемент должен быть объектом",
                    "cli.limits.extra_providers: entry must be an object"));
            }

            var provider = JsonRead.AsString(json["provider"]);
            if (!IsProviderId(provider))
            {
                throw Broken(L("cli.limits.extra_providers: неверный id провайдера",
                    "cli.limits.extra_providers: invalid provider id"));
            }

            if (!seen.Add(provider!))
            {
                throw Broken(L($"cli.limits.extra_providers: провайдер {provider} встречается дважды",
                    $"cli.limits.extra_providers: duplicate provider {provider}"));
            }

            var name = PluginText.Read(json["name"], provider!);
            var windows = ParseStringList(json["windows"], $"cli.limits.extra_providers.{provider}.windows", 10);
            var prefixes = ParseStringList(json["model_prefixes"], $"cli.limits.extra_providers.{provider}.model_prefixes", 30);
            list.Add(new PluginCliExtraLimits(provider!, name, windows, prefixes));
        }

        return list;
    }

    private static IReadOnlyList<PluginCliSetting> ParseSettings(JsonNode? node)
    {
        if (node is null)
        {
            return [];
        }

        if (node is not JsonArray arr || arr.Count > MaxSettings)
        {
            throw Broken(L($"cli.settings — список не более {MaxSettings} объектов",
                $"cli.settings must be a list of at most {MaxSettings} objects"));
        }

        var list = new List<PluginCliSetting>(arr.Count);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenLegacy = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in arr)
        {
            if (item is not JsonObject json)
            {
                throw Broken(L("cli.settings: элемент должен быть объектом", "cli.settings: entry must be an object"));
            }

            var key = JsonRead.AsString(json["key"]);
            if (key is null || !SettingKeyText().IsMatch(key))
            {
                throw Broken(L("cli.settings: key — строчные латинские буквы, цифры и _, начинается с буквы",
                    "cli.settings: key must match [a-z][a-z0-9_]*"));
            }

            if (!seenKeys.Add(key))
            {
                throw Broken(L($"cli.settings: ключ {key} встречается дважды", $"cli.settings: duplicate key {key}"));
            }

            var path = $"cli.settings.{key}";
            var kind = JsonRead.AsString(json["kind"]);
            if (kind is not ("choice" or "bool" or "number" or "text"))
            {
                throw Broken(L($"{path}.kind — choice, bool, number или text",
                    $"{path}.kind must be choice, bool, number or text"));
            }

            var roles = ParseSettingRoles(json["roles"], $"{path}.roles");
            if (json["label"] is null)
            {
                throw Broken(L($"{path}.label — обязательное поле", $"{path}.label is required"));
            }

            var label = PluginText.Read(json["label"], string.Empty);
            if (label.Main.Length == 0)
            {
                throw Broken(L($"{path}.label — непустой текст", $"{path}.label must be non-empty"));
            }

            var hint = json["hint"] is not null ? PluginText.Read(json["hint"], string.Empty) : null;
            if (hint is { Main.Length: 0 })
            {
                hint = null;
            }

            var choices = ParseSettingChoices(json["choices"], kind, $"{path}.choices");
            int? min = null;
            int? max = null;
            PluginText? unit = null;
            PluginText? placeholder = null;

            if (kind == "number")
            {
                if (json["min"] is not null)
                {
                    min = ReadInt(json, "min", 0, int.MinValue, int.MaxValue, $"{path}.min");
                }

                if (json["max"] is not null)
                {
                    max = ReadInt(json, "max", 0, int.MinValue, int.MaxValue, $"{path}.max");
                }

                if (min is not null && max is not null && min > max)
                {
                    throw Broken(L($"{path}: min больше max", $"{path}: min cannot be greater than max"));
                }

                unit = json["unit"] is not null ? PluginText.Read(json["unit"], string.Empty) : null;
                if (unit is { Main.Length: 0 })
                {
                    unit = null;
                }
            }
            else if (kind == "text")
            {
                placeholder = json["placeholder"] is not null ? PluginText.Read(json["placeholder"], string.Empty) : null;
                if (placeholder is { Main.Length: 0 })
                {
                    placeholder = null;
                }
            }

            var defaultValue = ParseSettingDefault(json["default"], kind, choices, min, max, $"{path}.default");
            var legacyKeys = ParseLegacyKeys(json["legacy_keys"], roles, seenLegacy, $"{path}.legacy_keys");

            list.Add(new PluginCliSetting(key, kind, roles, label, hint, defaultValue, choices, min, max, unit, placeholder, legacyKeys));
        }

        return list;
    }

    private static IReadOnlyList<string> ParseSettingRoles(JsonNode? node, string field)
    {
        if (node is not JsonArray arr || arr.Count == 0)
        {
            throw Broken(L($"{field} — непустой список ролей", $"{field} must be a non-empty list of roles"));
        }

        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            var role = JsonRead.AsString(item);
            if (role is null || !ValidSettingRoles.Contains(role))
            {
                throw Broken(L($"{field}: неизвестная роль «{role}»", $"{field}: unknown role \"{role}\""));
            }

            if (!list.Contains(role, StringComparer.Ordinal))
            {
                list.Add(role);
            }
        }

        return list;
    }

    private static IReadOnlyList<PluginCliSettingChoice> ParseSettingChoices(JsonNode? node, string kind, string field)
    {
        if (kind != "choice")
        {
            return [];
        }

        if (node is not JsonArray arr || arr.Count == 0 || arr.Count > MaxSettingChoices)
        {
            throw Broken(L($"{field} — непустой список не более {MaxSettingChoices} вариантов",
                $"{field} must be a non-empty list of at most {MaxSettingChoices} choices"));
        }

        var list = new List<PluginCliSettingChoice>(arr.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in arr)
        {
            if (item is not JsonObject obj)
            {
                throw Broken(L($"{field}: вариант должен быть объектом {{value, label}}",
                    $"{field}: choice must be an object {{value, label}}"));
            }

            var value = JsonRead.AsString(obj["value"]);
            if (value is null)
            {
                throw Broken(L($"{field}: у варианта должна быть строка value", $"{field}: choice requires a string value"));
            }

            if (!seen.Add(value))
            {
                throw Broken(L($"{field}: значение «{value}» встречается дважды", $"{field}: duplicate value \"{value}\""));
            }

            if (obj["label"] is null)
            {
                throw Broken(L($"{field}: у варианта должно быть поле label", $"{field}: choice requires label"));
            }

            var label = PluginText.Read(obj["label"], string.Empty);
            if (label.Main.Length == 0)
            {
                throw Broken(L($"{field}: label варианта не может быть пустым", $"{field}: choice label must be non-empty"));
            }

            list.Add(new PluginCliSettingChoice(value, label));
        }

        return list;
    }

    private static JsonNode ParseSettingDefault(
        JsonNode? node,
        string kind,
        IReadOnlyList<PluginCliSettingChoice> choices,
        int? min,
        int? max,
        string field)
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

        switch (kind)
        {
            case "choice":
                if (JsonRead.AsString(node) is not { } choiceStr)
                {
                    throw Broken(L($"{field} — строка", $"{field} must be a string"));
                }

                if (!choices.Any(c => c.Value == choiceStr))
                {
                    throw Broken(L($"{field}: значение «{choiceStr}» не входит в choices",
                        $"{field}: value \"{choiceStr}\" is not in choices"));
                }

                return JsonValue.Create(choiceStr);

            case "bool":
                if (node is not JsonValue bv || bv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw Broken(L($"{field} — true или false", $"{field} must be true or false"));
                }

                return JsonValue.Create(bv.GetValue<bool>());

            case "number":
                if (node is not JsonValue nv || nv.GetValueKind() != JsonValueKind.Number || !nv.TryGetValue(out int n))
                {
                    throw Broken(L($"{field} — целое число", $"{field} must be an integer"));
                }

                if ((min is not null && n < min) || (max is not null && n > max))
                {
                    throw Broken(L($"{field} вне допустимого диапазона", $"{field} is out of range"));
                }

                return JsonValue.Create(n);

            default:
                if (JsonRead.AsString(node) is not { } textStr)
                {
                    throw Broken(L($"{field} — строка", $"{field} must be a string"));
                }

                return JsonValue.Create(textStr);
        }
    }

    private static IReadOnlyDictionary<string, string>? ParseLegacyKeys(
        JsonNode? node,
        IReadOnlyList<string> roles,
        HashSet<string> seenLegacy,
        string field)
    {
        if (node is null)
        {
            return null;
        }

        if (node is not JsonObject obj)
        {
            throw Broken(L($"{field} — объект {{role: key}}", $"{field} must be an object {{role: key}}"));
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (role, value) in obj)
        {
            if (!roles.Contains(role, StringComparer.Ordinal))
            {
                throw Broken(L($"{field}: роль «{role}» не объявлена в roles",
                    $"{field}: role \"{role}\" is not listed in roles"));
            }

            var legacyKey = JsonRead.AsString(value);
            if (legacyKey is null || !SettingKeyText().IsMatch(legacyKey))
            {
                throw Broken(L($"{field}.{role}: неверный ключ конфига", $"{field}.{role}: invalid config key"));
            }

            if (!seenLegacy.Add(legacyKey))
            {
                throw Broken(L($"{field}: ключ «{legacyKey}» встречается дважды",
                    $"{field}: duplicate legacy key \"{legacyKey}\""));
            }

            map[role] = legacyKey;
        }

        return map.Count > 0 ? map : null;
    }

    private static string? ParseOptionalPath(JsonNode? node, string field, string? requiredExtension)
    {
        if (node is null)
        {
            return null;
        }

        var path = (JsonRead.AsString(node) ?? string.Empty).Trim();
        if (path.Length == 0 || Path.IsPathRooted(path) || path.Contains("..", StringComparison.Ordinal))
        {
            throw Broken(L($"{field} — относительный путь внутри пакета", $"{field} must be a relative path inside the package"));
        }

        if (requiredExtension is not null && !path.EndsWith(requiredExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw Broken(L($"{field} должен быть файлом {requiredExtension}", $"{field} must be a {requiredExtension} file"));
        }

        return path;
    }

    private static IReadOnlyList<string> ParseStringList(JsonNode? node, string field, int max)
    {
        if (node is null)
        {
            return [];
        }

        if (node is not JsonArray arr || arr.Count > max)
        {
            throw Broken(L($"{field} — список строк, не больше {max}", $"{field} must be a list of at most {max} strings"));
        }

        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            if (JsonRead.AsString(item) is not { Length: > 0 } s)
            {
                throw Broken(L($"{field} — список непустых строк", $"{field} must be a list of non-empty strings"));
            }

            if (!list.Contains(s, StringComparer.Ordinal))
            {
                list.Add(s);
            }
        }

        return list;
    }

    private static bool ReadFlag(JsonObject json, string field, bool fallback, string? path = null) => json[field]?.GetValueKind() switch
    {
        null => fallback,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw Broken(L($"{path ?? "cli." + field} — true или false", $"{path ?? "cli." + field} must be true or false")),
    };

    private static int ReadInt(JsonObject json, string field, int fallback, int min, int max, string? path = null)
    {
        if (json[field] is not { } node)
        {
            return fallback;
        }

        if (node is JsonValue val && node.GetValueKind() == JsonValueKind.Number && val.TryGetValue(out int n) && n >= min && n <= max)
        {
            return n;
        }

        var label = path ?? $"cli.{field}";
        throw Broken(L($"{label} — целое число от {min} до {max}", $"{label} must be an integer from {min} to {max}"));
    }

    private static AiflowError Broken(string what) => new($"{PluginManifest.FileName}: {what}");

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,31}\z")]
    private static partial Regex CliIdText();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9_-]{0,31}\z")]
    private static partial Regex ProviderIdText();

    [GeneratedRegex(@"\A(con|prn|aux|nul|com[0-9]|lpt[0-9])\z")]
    private static partial Regex DeviceName();

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,63}\z")]
    private static partial Regex SettingKeyText();
}
