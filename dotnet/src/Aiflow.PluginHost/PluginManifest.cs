using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Core;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary><c>plugin.json</c> in the root of a package.</summary>
public sealed partial record PluginManifest(string Id, PluginText Name, PluginText Description, string Version, PluginApi Api, string Entry,
    IReadOnlyList<string> Rights)
{
    public const string FileName = "plugin.json";

    /// <summary>The tools for agents; only with the right <c>agents.tools</c>.</summary>
    public IReadOnlyList<PluginTool> Tools { get; init; } = [];

    /// <summary>The agents of the plugin; only with the right <c>agents</c>.</summary>
    public IReadOnlyList<PluginAgent> Agents { get; init; } = [];

    /// <summary>The checks of the runs of <see cref="Agents"/>.</summary>
    public IReadOnlyList<PluginAgentCheck> Checks { get; init; } = [];

    /// <summary>The CLI integration declared by this plugin; only with the right <c>cli</c>.</summary>
    public PluginCli? Cli { get; init; }

    /// <summary>
    /// An id: lowercase letters, digits and hyphens. It is also a folder name, so the device names of Windows are no ids.
    /// </summary>
    public static bool IsId(string? text) => text is not null && IdText().IsMatch(text) && !DeviceName().IsMatch(text);

    /// <summary>A version: 2 to 4 numbers and an optional pre-release part. It is also a part of a folder name.</summary>
    public static bool IsVersion(string? text) => text is not null && VersionText().IsMatch(text);

    /// <summary>The manifest of an unpacked package.</summary>
    /// <exception cref="AiflowError">There is none, or it is broken: the text says what is wrong.</exception>
    public static PluginManifest Read(string folder)
    {
        var path = Path.Combine(folder, FileName);
        if (!File.Exists(path))
        {
            throw new AiflowError(L($"в пакете нет файла {FileName}", $"the package has no file {FileName}"));
        }

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new AiflowError($"{FileName}: {e.Message}");
        }

        return Parse(text);
    }

    /// <summary>The manifest of the text of <c>plugin.json</c>.</summary>
    /// <exception cref="AiflowError">It is broken: the text says what is wrong.</exception>
    public static PluginManifest Parse(string text)
    {
        if (!AiflowJson.TryParse(text, out var node) || node is not JsonObject json)
        {
            throw Broken(L("это не объект JSON", "it is not a JSON object"));
        }

        var id = JsonRead.AsString(json["id"]);
        if (!IsId(id))
        {
            throw Broken(L("id — строчные латинские буквы, цифры и дефисы", "id has lowercase letters, digits and hyphens"));
        }

        var version = JsonRead.AsString(json["version"]);
        if (!IsVersion(version))
        {
            throw Broken(L("version — числа через точку, например 1.2.0", "version is numbers with dots, for example 1.2.0"));
        }

        if (!PluginApi.TryParse(JsonRead.AsString(json["api"]), out var api))
        {
            throw Broken(L("api — версия API плагинов, например \"1.0\"", "api is the version of the plugin API, for example \"1.0\""));
        }

        var entry = JsonRead.AsString(json["entry"]) ?? string.Empty;
        if (!entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || entry.IndexOfAny(['/', '\\', ':']) >= 0)
        {
            throw Broken(L("entry — имя DLL в корне пакета", "entry is the name of a DLL in the root of the package"));
        }

        var rights = new List<string>();
        if (json["rights"] is { } list)
        {
            if (list is not JsonArray items || items.Any(r => JsonRead.AsString(r) is not { Length: > 0 and <= 100 }))
            {
                throw Broken(L("rights — список имён прав", "rights is a list of names"));
            }

            rights.AddRange(items.Select(r => JsonRead.AsString(r)!).Distinct(StringComparer.Ordinal));
        }

        var (tools, checks) = (PluginTool.Parse(json["tools"], rights), PluginAgentCheck.Parse(json["checks"], rights));
        var cli = PluginCli.Parse(json["cli"], rights);
        return new PluginManifest(id!, PluginText.Read(json["name"], id!), PluginText.Read(json["description"], string.Empty), version!, api,
            entry, rights)
        {
            Tools = tools,
            Checks = checks,
            Agents = PluginAgent.Parse(json["agents"], id!, rights, tools, checks),
            Cli = cli,
        };
    }

    /// <summary>What is wrong with the files that the tools, the checks, the agents and the CLI name.</summary>
    internal IEnumerable<string> FileProblems(string folder) => Tools.SelectMany(t => t.FileProblems(folder))
        .Concat(Checks.SelectMany(c => c.FileProblems(folder)))
        .Concat(Agents.SelectMany(a => a.FileProblems(folder)))
        .Concat(Cli?.FileProblems(folder) ?? []);

    private static AiflowError Broken(string what) => new($"{FileName}: {what}");

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,63}\z")]
    private static partial Regex IdText();

    [GeneratedRegex(@"\A(con|prn|aux|nul|com[0-9]|lpt[0-9])\z")]
    private static partial Regex DeviceName();

    [GeneratedRegex(@"\A[0-9]{1,9}(\.[0-9]{1,9}){1,3}(-[0-9A-Za-z]+([.-][0-9A-Za-z]+){0,8})?\z")]
    private static partial Regex VersionText();
}
