using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>What an agent runs on: one entry of its <c>runs_on</c>, or the choice of the user.</summary>
/// <param name="Cli">An id of <see cref="CliCatalog"/>, or one that this aiflow does not know.</param>
/// <param name="Model">Empty: the default of the CLI.</param>
/// <param name="Effort">Empty: the default of the CLI.</param>
public sealed record PluginAgentCli(string Cli, string Model, string Effort)
{
    private const int MaxCli = 80;
    private const int MaxModel = 200;

    /// <summary>The checked entry. An unknown CLI is no error: one entry for a newer aiflow must not shut out this one.</summary>
    /// <exception cref="AiflowError">A field is wrong: the text names it.</exception>
    public static PluginAgentCli Of(JsonObject entry) =>
        Of(entry, (field, ru, en) => new AiflowError(field.Length == 0 ? L(ru, en) : $"{field}: {L(ru, en)}"));

    /// <param name="entry">The object of the entry.</param>
    /// <param name="wrong">The error for a field (empty: the whole entry) with its text in Russian and in English.</param>
    internal static PluginAgentCli Of(JsonObject entry, Func<string, string, string, AiflowError> wrong)
    {
        string Line(string field, int most) => entry[field] is null ? string.Empty
            : JsonRead.AsString(entry[field])?.Trim() is { } text && text.Length <= most && !text.Any(char.IsControl) && !text.StartsWith('-')
                ? text
                : throw wrong(field, $"одна строка до {most} знаков", $"one line up to {most} characters");

        var (cli, model, effort) = (Line("cli", MaxCli), Line("model", MaxModel), Line("effort", MaxCli).ToLowerInvariant());
        if (cli.Length == 0)
        {
            throw wrong(string.Empty, "у записи нет cli", "an entry has no cli");
        }

        if (CliRegistry.Current.Find(cli) is not { } plugin)
        {
            return new PluginAgentCli(cli, model, effort);
        }

        var efforts = plugin.Capabilities.Efforts;
        if (effort.Length > 0 && !efforts.Contains(effort, StringComparer.Ordinal))
        {
            throw efforts.Count > 0
                ? wrong(string.Empty, $"effort у {plugin.Name} — одно из {string.Join(", ", efforts)}", $"the effort of {plugin.Name} is one of {string.Join(", ", efforts)}")
                : wrong(string.Empty, $"effort у {plugin.Name} не настраивается", $"{plugin.Name} has no effort setting");
        }

        if (plugin.Capabilities.ModelFormat == "alias")
        {
            try
            {
                model = Models.CheckModelField("model", model) ?? string.Empty;
            }
            catch (AiflowError e)
            {
                throw wrong(string.Empty, e.Message, e.Message);
            }
        }

        return new PluginAgentCli(cli, model, effort);
    }

    public JsonObject Json() => new() { ["cli"] = Cli, ["model"] = Model, ["effort"] = Effort };
}

/// <summary>An agent of a plugin, one entry of <c>agents</c> in <c>plugin.json</c>.</summary>
public sealed record PluginAgent
{
    /// <summary>The largest number of agents of one plugin.</summary>
    public const int Most = 20;

    private const int MaxInstructions = 64 * 1024;
    private const int MaxSchema = 32 * 1024;
    private const int MaxRunsOn = 10;
    private const int MaxAttempts = 5;
    private const int DefaultAttempts = 3;
    private const int MaxTimeoutMinutes = 240;
    private const int DefaultTimeoutMinutes = 45;

    public required string Name { get; init; }

    /// <summary>For the user.</summary>
    public required PluginText Title { get; init; }

    /// <summary>For the user.</summary>
    public required PluginText Description { get; init; }

    /// <summary>The file with the instructions, a path in the package.</summary>
    public required string Instructions { get; init; }

    /// <summary><see cref="AgentAccess"/>.</summary>
    public required string Access { get; init; }

    /// <summary>An own tool by its name, one of another plugin as <c>&lt;plugin&gt;/&lt;tool&gt;</c>.</summary>
    public IReadOnlyList<string> Tools { get; init; } = [];

    /// <summary>The checks before the work.</summary>
    public IReadOnlyList<string> Before { get; init; } = [];

    /// <summary>The checks of the result.</summary>
    public IReadOnlyList<string> After { get; init; } = [];

    /// <summary>The format of the result, one of <see cref="AgentRun"/>.</summary>
    public required string Format { get; init; }

    /// <summary>The file with the JSON Schema of the result, a path in the package; null: any result of the format.</summary>
    public string? Schema { get; init; }

    /// <summary>The CLIs in the order of the choice.</summary>
    public required IReadOnlyList<PluginAgentCli> RunsOn { get; init; }

    public int Attempts { get; init; } = DefaultAttempts;

    public int TimeoutMinutes { get; init; } = DefaultTimeoutMinutes;

    /// <summary>Other plugins may start it.</summary>
    public bool Shared { get; init; }

    /// <summary>The tools of other plugins.</summary>
    public IReadOnlyList<string> ForeignTools => [.. Tools.Where(IsForeign)];

    /// <summary>The plugin and the tool of an entry of <see cref="Tools"/>.</summary>
    /// <param name="own">The plugin that has the agent.</param>
    public static (string Plugin, string Tool) ToolOf(string entry, string own) =>
        entry.IndexOf('/') is var at and >= 0 ? (entry[..at], entry[(at + 1)..]) : (own, entry);

    /// <summary>The text of the instructions.</summary>
    /// <exception cref="AiflowError">The file is missing, outside the package, empty or too long.</exception>
    public string ReadInstructions(string folder) => ReadFile("instructions", Instructions, MaxInstructions, folder) is var text && !string.IsNullOrWhiteSpace(text)
        ? text
        : throw new AiflowError(L($"{What("instructions")}: файл пуст: {Instructions}", $"{What("instructions")}: the file is empty: {Instructions}"));

    /// <summary>The schema of the result; null: there is none.</summary>
    /// <exception cref="AiflowError">The file is missing, outside the package or too long, or the schema cannot be used.</exception>
    public JsonNode? ReadSchema(string folder)
    {
        if (Schema is null)
        {
            return null;
        }

        if (!AiflowJson.TryParse(ReadFile("result.schema", Schema, MaxSchema, folder), out var schema) || schema is null)
        {
            throw new AiflowError(L($"{What("result.schema")}: это не JSON: {Schema}", $"{What("result.schema")}: it is not JSON: {Schema}"));
        }

        return JsonSchemaCheck.Problems(schema) is { Count: > 0 } problems
            ? throw new AiflowError($"{What("result.schema")}: {Schema}: {string.Join("; ", problems.Take(JsonSchemaCheck.MostPlaces))}")
            : schema;
    }

    /// <summary>What is wrong with the files.</summary>
    internal IEnumerable<string> FileProblems(string folder)
    {
        foreach (var read in new Action[] { () => ReadInstructions(folder), () => ReadSchema(folder) })
        {
            string? problem = null;
            try
            {
                read();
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
    }

    /// <summary>The agents of a manifest.</summary>
    /// <param name="own">The id of the plugin.</param>
    /// <exception cref="AiflowError">A rule is broken: the text names the agent and the field.</exception>
    internal static IReadOnlyList<PluginAgent> Parse(JsonNode? node, string own, IReadOnlyList<string> rights, IReadOnlyList<PluginTool> tools,
        IReadOnlyList<PluginAgentCheck> checks) =>
        ManifestItem.List(node, "agents", Most, PluginRights.Agents, rights, item => Parse(item, own, tools, checks));

    private static PluginAgent Parse(ManifestItem item, string own, IReadOnlyList<PluginTool> tools, IReadOnlyList<PluginAgentCheck> checks)
    {
        var instructions = JsonRead.AsString(item["instructions"]);
        if (instructions is null || !instructions.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            throw item.Wrong("instructions", "путь к файлу .md в пакете", "the path of a .md file in the package");
        }

        var access = JsonRead.AsString(item["access"]);
        if (access is not (AgentAccess.Read or AgentAccess.Write))
        {
            throw item.Wrong("access", "read (только читает) или write", "read (only reads) or write");
        }

        var result = item["result"] as JsonObject;
        var format = JsonRead.AsString(result?["format"]);
        if (format is not (AgentRun.Json or AgentRun.Markdown or AgentRun.PlainText))
        {
            throw item.Wrong("result", "объект, в нём format: json, markdown или text", "an object with a format: json, markdown or text");
        }

        var schema = JsonRead.AsString(result!["schema"]);
        if (result["schema"] is not null && (schema is not { Length: > 0 } || format != AgentRun.Json))
        {
            throw item.Wrong("result.schema", "путь к файлу в пакете, только для format json", "the path of a file in the package, only for the format json");
        }

        return new PluginAgent
        {
            Name = item.Name,
            Title = PluginText.Read(item["title"], item.Name),
            Description = item.Text("description"),
            Instructions = instructions,
            Access = access,
            Tools = ToolsOf(item, own, access, tools),
            Before = ChecksOf(item, "before", checks),
            After = ChecksOf(item, "after", checks),
            Format = format,
            Schema = schema,
            RunsOn = RunsOnOf(item),
            Attempts = item.Whole("attempts", MaxAttempts, DefaultAttempts),
            TimeoutMinutes = item.Whole("timeout_minutes", MaxTimeoutMinutes, DefaultTimeoutMinutes),
            Shared = item.Flag("shared"),
        };
    }

    private static IReadOnlyList<string> ToolsOf(ManifestItem item, string own, string access, IReadOnlyList<PluginTool> tools)
    {
        var names = item.Names(item["tools"], "tools");
        foreach (var name in names)
        {
            var (plugin, tool) = ToolOf(name, own);
            if (IsForeign(name))
            {
                if (!PluginManifest.IsId(plugin) || !ManifestItem.IsName(tool) || plugin == own)
                {
                    throw item.Wrong("tools", $"свой инструмент — по имени, чужой — «плагин/инструмент»: {name}",
                        $"an own tool by its name, one of another plugin as \"plugin/tool\": {name}");
                }
            }
            else if (tools.FirstOrDefault(t => t.Name == name) is not { } known)
            {
                throw item.Wrong("tools", $"в tools плагина нет инструмента {name}", $"the tools of the plugin have no {name}");
            }
            else if (known.Write && access == AgentAccess.Read)
            {
                throw item.Wrong("tools", $"агент только читает, а инструмент {name} меняет данные", $"the agent only reads, and the tool {name} changes data");
            }
        }

        return names;
    }

    private static IReadOnlyList<string> ChecksOf(ManifestItem item, string phase, IReadOnlyList<PluginAgentCheck> checks)
    {
        var field = $"checks.{phase}";
        if (item["checks"] is not (null or JsonObject))
        {
            throw item.Wrong("checks", "объект со списками before и after", "an object with the lists before and after");
        }

        var names = item.Names((item["checks"] as JsonObject)?[phase], field);
        return names.FirstOrDefault(n => checks.All(c => c.Name != n)) is { } unknown
            ? throw item.Wrong(field, $"в checks плагина нет проверки {unknown}", $"the checks of the plugin have no {unknown}")
            : names;
    }

    private static List<PluginAgentCli> RunsOnOf(ManifestItem item) =>
        item["runs_on"] is JsonArray { Count: >= 1 and <= MaxRunsOn } entries && entries.All(e => e is JsonObject)
            ? [.. entries.Select(e => PluginAgentCli.Of((JsonObject)e!, (field, ru, en) => item.Wrong(field.Length == 0 ? "runs_on" : $"runs_on: {field}", ru, en)))]
            : throw item.Wrong("runs_on", $"список от 1 до {MaxRunsOn} объектов с cli", $"a list of 1 to {MaxRunsOn} objects with a cli");

    private static bool IsForeign(string tool) => tool.Contains('/', StringComparison.Ordinal);

    private string What(string field) => L($"агент {Name}: {field}", $"the agent {Name}: {field}");

    // an update of the plugin can delete the folder during the reading: an error, not a crash
    private string ReadFile(string field, string file, int most, string folder)
    {
        try
        {
            var path = PackagePaths.FileOf(What(field), file, folder);
            return new FileInfo(path).Length <= most ? File.ReadAllText(path)
                : throw new AiflowError(L($"{What(field)}: файл больше {most / 1024} КБ: {file}", $"{What(field)}: the file is more than {most / 1024} KB: {file}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new AiflowError($"{What(field)}: {e.Message}");
        }
    }
}
