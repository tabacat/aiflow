using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Core;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>A tool for agents, one entry of <c>tools</c> in <c>plugin.json</c>.</summary>
/// <param name="Write">It changes something; the promise of the author, nothing checks it.</param>
/// <param name="Input">The JSON Schema of its arguments; null: it takes none.</param>
/// <param name="Shared">Agents of other plugins may call it.</param>
/// <param name="Timeout">In seconds.</param>
/// <param name="Script">The program and its arguments; null: a method of the plugin.</param>
/// <param name="ScriptWindows">The same for Windows, when it differs.</param>
public sealed partial record PluginTool(string Name, string Description, bool Write, JsonObject? Input, bool Shared, int Timeout,
    IReadOnlyList<string>? Script, IReadOnlyList<string>? ScriptWindows)
{
    /// <summary>The largest number of tools of one plugin.</summary>
    public const int Most = 50;

    /// <summary>The largest text of the arguments of a call, in bytes.</summary>
    public const int MaxArguments = 256 * 1024;

    /// <summary>So many calls of one plugin run at the same time.</summary>
    public const int Parallel = 8;

    /// <summary>In a script: the folder of the package. What follows up to the end of the argument is a path in it.</summary>
    private const string Package = "{package}";

    private const int MaxDescription = 1000;
    private const int MaxInput = 32 * 1024;
    private const int MaxTimeout = 300;
    private const int DefaultTimeout = 60;

    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The script on this system; null: a method.</summary>
    public IReadOnlyList<string>? Command => OperatingSystem.IsWindows() ? ScriptWindows ?? Script : Script;

    /// <summary>What the caller reads when the time limit is over.</summary>
    public string TimedOut => L($"инструмент {Name} не ответил за {Timeout} с и остановлен", $"the tool {Name} did not answer in {Timeout} s and was stopped");

    /// <summary>The arguments of a call as the text for the tool; none are an empty object.</summary>
    /// <exception cref="AiflowError">They are not a JSON object, or too long.</exception>
    public static string Arguments(JsonNode? arguments)
    {
        if (arguments is not (null or JsonObject))
        {
            throw new AiflowError(L("аргументы инструмента — объект JSON", "the arguments of a tool are a JSON object"));
        }

        var text = arguments?.ToJsonString(Readable) ?? "{}";
        return Encoding.UTF8.GetByteCount(text) <= MaxArguments ? text
            : throw new AiflowError(L($"аргументы инструмента больше {MaxArguments / 1024} КБ", $"the arguments of a tool are more than {MaxArguments / 1024} KB"));
    }

    /// <summary>A part of a script with the real path in the place of <c>{package}</c>.</summary>
    internal static string Resolve(string part, string folder) =>
        PathIn(part, folder) is { } path ? part[..part.IndexOf(Package, StringComparison.Ordinal)] + path : part;

    /// <summary>What is wrong with the files of the scripts, for every system.</summary>
    internal IEnumerable<string> FileProblems(string folder)
    {
        var root = Root(folder);
        foreach (var part in (Script ?? []).Concat(ScriptWindows ?? []).Distinct(StringComparer.Ordinal))
        {
            if (PathIn(part, folder) is not { } path)
            {
                continue;
            }

            if (path != root && !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                yield return L($"инструмент {Name}: путь ведёт из пакета наружу: {part}", $"the tool {Name}: the path leads out of the package: {part}");
            }
            else if (!Path.Exists(path))
            {
                yield return L($"инструмент {Name}: в пакете нет {part}", $"the tool {Name}: the package has no {part}");
            }
        }
    }

    /// <summary>The tools of a manifest.</summary>
    /// <exception cref="AiflowError">A rule is broken: the text names the tool and the field.</exception>
    internal static IReadOnlyList<PluginTool> Parse(JsonNode? node, IReadOnlyList<string> rights)
    {
        if (node is null)
        {
            return [];
        }

        if (!rights.Contains(PluginRights.AgentsTools))
        {
            throw Broken(L($"есть tools, но нет права «{PluginRights.AgentsTools}» в rights",
                $"there are tools, but rights has no \"{PluginRights.AgentsTools}\""));
        }

        if (node is not JsonArray { Count: <= Most } items || items.Any(i => i is not JsonObject))
        {
            throw Broken(L($"tools — список инструментов, не больше {Most}", $"tools is a list of at most {Most} tools"));
        }

        List<PluginTool> tools = [.. items.Select(i => Parse((JsonObject)i!))];
        return tools.GroupBy(t => t.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } same
            ? throw Broken(L($"в tools два инструмента {same.Key}", $"tools has {same.Key} twice"))
            : tools;
    }

    private static PluginTool Parse(JsonObject json)
    {
        var name = JsonRead.AsString(json["name"]);
        if (name is null || !NameText().IsMatch(name))
        {
            throw Broken(L($"tools: name — от 1 до 32 строчных латинских букв, цифр и _, первая — буква: {json["name"]?.ToJsonString()}",
                $"tools: name has 1 to 32 lowercase letters, digits and _, a letter first: {json["name"]?.ToJsonString()}"));
        }

        AiflowError Wrong(string field, string ru, string en) => Broken($"tools: {name}: {field} — {L(ru, en)}");

        var description = JsonRead.AsString(json["description"])?.Trim();
        if (description is not { Length: > 0 and <= MaxDescription })
        {
            throw Wrong("description", $"текст до {MaxDescription} знаков: по нему модель выбирает инструмент",
                $"a text up to {MaxDescription} characters: the model selects the tool by it");
        }

        var access = JsonRead.AsString(json["access"]);
        if (access is not ("read" or "write"))
        {
            throw Wrong("access", "read (ничего не меняет) или write", "read (changes nothing) or write");
        }

        var input = json["input"] as JsonObject;
        if (json["input"] is not null
            && (JsonRead.AsString(input?["type"]) != "object" || Encoding.UTF8.GetByteCount(input!.ToJsonString(Readable)) > MaxInput))
        {
            throw Wrong("input", $"JSON Schema с \"type\": \"object\", до {MaxInput / 1024} КБ", $"a JSON Schema with \"type\": \"object\", up to {MaxInput / 1024} KB");
        }

        var shared = json["shared"]?.GetValueKind();
        if (shared is not (null or JsonValueKind.True or JsonValueKind.False))
        {
            throw Wrong("shared", "true или false", "true or false");
        }

        var timeout = DefaultTimeout;
        if (json["timeout"] is { } given
            && !(given is JsonValue number && given.GetValueKind() == JsonValueKind.Number && number.TryGetValue(out timeout) && timeout is >= 1 and <= MaxTimeout))
        {
            throw Wrong("timeout", $"целое число секунд от 1 до {MaxTimeout}", $"a whole number of seconds from 1 to {MaxTimeout}");
        }

        IReadOnlyList<string>? ScriptOf(string field)
        {
            if (json[field] is not { } value)
            {
                return null;
            }

            if (value is not JsonArray { Count: > 0 } parts || parts.Any(p => JsonRead.AsString(p) is null))
            {
                throw Wrong(field, "список текстов: программа и её аргументы", "a list of texts: the program and its arguments");
            }

            List<string> command = [.. parts.Select(p => JsonRead.AsString(p)!)];
            // a relative path would depend on the working folder; the paths of both systems count, whatever this one is
            return command[0].Length > 0 && (command[0].StartsWith(Package, StringComparison.Ordinal) || command[0].IndexOfAny(['/', '\\']) < 0
                || command[0][0] is '/' or '\\' || FullWindowsPath().IsMatch(command[0]))
                ? command
                : throw Wrong(field, $"программа — имя из PATH, путь с {Package} или полный путь", $"the program is a name in PATH, a path with {Package} or a full path");
        }

        return new PluginTool(name, description, access == "write", input, shared == JsonValueKind.True, timeout, ScriptOf("script"), ScriptOf("script_windows"));
    }

    private static AiflowError Broken(string what) => new($"{PluginManifest.FileName}: {what}");

    private static string Root(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    /// <summary>The full path that this part of a script names with <c>{package}</c>, or null. Both slashes separate on every system.</summary>
    private static string? PathIn(string part, string folder)
    {
        var at = part.IndexOf(Package, StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        var inside = part[(at + Package.Length)..].Replace('\\', '/').TrimStart('/');
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Root(folder), inside)));
    }

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,31}\z")]
    private static partial Regex NameText();

    [GeneratedRegex(@"\A[A-Za-z]:[/\\]")]
    private static partial Regex FullWindowsPath();
}
