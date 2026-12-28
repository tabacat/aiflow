using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Core;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>One entry of a list in <c>plugin.json</c> (a tool, an agent, a check): what the lists have in common.</summary>
/// <param name="list">The field of the manifest: an error names it, the entry and its field.</param>
internal sealed partial class ManifestItem(string list, string name, JsonObject json)
{
    private const int MaxList = 50;

    public string Name { get; } = name;

    public JsonNode? this[string field] => json[field];

    /// <summary>The entries of a list, each name once.</summary>
    /// <param name="right">The right that the list needs.</param>
    /// <exception cref="AiflowError">A rule is broken: the text names the entry and the field.</exception>
    public static IReadOnlyList<T> List<T>(JsonNode? node, string list, int most, string right, IReadOnlyList<string> rights, Func<ManifestItem, T> parse)
    {
        if (node is null)
        {
            return [];
        }

        if (!rights.Contains(right))
        {
            throw Broken(L($"есть {list}, но нет права «{right}» в rights", $"there is {list}, but rights has no \"{right}\""));
        }

        if (node is not JsonArray array || array.Count > most || array.Any(i => i is not JsonObject))
        {
            throw Broken(L($"{list} — список объектов, не больше {most}", $"{list} is a list of at most {most} objects"));
        }

        List<ManifestItem> items = [.. array.Select(i => new ManifestItem(list, NameOf(list, (JsonObject)i!), (JsonObject)i!))];
        if (items.GroupBy(i => i.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } same)
        {
            throw Broken(L($"в {list} имя {same.Key} встречается дважды", $"{list} has {same.Key} twice"));
        }

        return [.. items.Select(parse)];
    }

    public static bool IsName(string? text) => text is not null && NameText().IsMatch(text);

    public static AiflowError Broken(string what) => new($"{PluginManifest.FileName}: {what}");

    public AiflowError Wrong(string field, string ru, string en) => Broken($"{list}: {Name}: {field} — {L(ru, en)}");

    /// <summary>A text for the user that must be there.</summary>
    public PluginText Text(string field) => PluginText.Read(json[field], string.Empty) is { Main.Length: > 0 } text
        ? text
        : throw Wrong(field, "нужен текст для пользователя", "a text for the user is needed");

    /// <summary>A whole number from 1 to <paramref name="most"/>.</summary>
    public int Whole(string field, int most, int fallback)
    {
        var number = fallback;
        return json[field] is not { } given
            || (given is JsonValue value && given.GetValueKind() == JsonValueKind.Number && value.TryGetValue(out number) && number >= 1 && number <= most)
            ? number
            : throw Wrong(field, $"целое число от 1 до {most}", $"a whole number from 1 to {most}");
    }

    /// <summary>A switch; without the field it is off.</summary>
    public bool Flag(string field) => json[field]?.GetValueKind() switch
    {
        null or JsonValueKind.False => false,
        JsonValueKind.True => true,
        _ => throw Wrong(field, "true или false", "true or false"),
    };

    /// <summary>A list of different texts; without the field none.</summary>
    /// <param name="shown">The field in an error.</param>
    public IReadOnlyList<string> Names(JsonNode? node, string shown)
    {
        if (node is null)
        {
            return [];
        }

        if (node is not JsonArray { Count: <= MaxList } items || items.Any(i => JsonRead.AsString(i) is null))
        {
            throw Wrong(shown, $"список имён, не больше {MaxList}", $"a list of at most {MaxList} names");
        }

        List<string> names = [.. items.Select(i => JsonRead.AsString(i)!)];
        return names.GroupBy(n => n, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } same
            ? throw Wrong(shown, $"{same.Key} встречается дважды", $"{same.Key} is there twice")
            : names;
    }

    /// <summary>The program and its arguments in <paramref name="field"/>; null: there is no field.</summary>
    public IReadOnlyList<string>? Script(string field)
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
        return PackagePaths.IsProgram(command[0])
            ? command
            : throw Wrong(field, $"программа — имя из PATH, путь с {PackagePaths.Package} или полный путь",
                $"the program is a name in PATH, a path with {PackagePaths.Package} or a full path");
    }

    private static string NameOf(string list, JsonObject json) => JsonRead.AsString(json["name"]) is { } name && IsName(name)
        ? name
        : throw Broken(L($"{list}: name — от 1 до 32 строчных латинских букв, цифр и _, первая — буква: {json["name"]?.ToJsonString()}",
            $"{list}: name has 1 to 32 lowercase letters, digits and _, a letter first: {json["name"]?.ToJsonString()}"));

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,31}\z")]
    private static partial Regex NameText();
}

/// <summary>The paths of a package that its manifest names.</summary>
internal static partial class PackagePaths
{
    /// <summary>In a script: the folder of the package. What follows up to the end of the argument is a path in it.</summary>
    public const string Package = "{package}";

    /// <summary>
    /// A name in PATH, a path with <see cref="Package"/> or a full path. A relative path would depend on the working folder; the
    /// paths of both systems count, whatever this one is.
    /// </summary>
    public static bool IsProgram(string program) => program.Length > 0 && (program.StartsWith(Package, StringComparison.Ordinal)
        || program.IndexOfAny(['/', '\\']) < 0 || program[0] is '/' or '\\' || FullWindowsPath().IsMatch(program));

    /// <summary>The script for this system; null: a method.</summary>
    public static IReadOnlyList<string>? Command(IReadOnlyList<string>? script, IReadOnlyList<string>? windows) =>
        OperatingSystem.IsWindows() ? windows ?? script : script;

    /// <summary>A part of a script with the real path in the place of <see cref="Package"/>.</summary>
    public static string Resolve(string part, string folder) =>
        InPart(part, folder) is { } path ? part[..part.IndexOf(Package, StringComparison.Ordinal)] + path : part;

    /// <summary>What is wrong with the files of the scripts of one entry, for every system.</summary>
    /// <param name="what">The entry, for the error.</param>
    public static IEnumerable<string> Problems(string what, IReadOnlyList<string>? script, IReadOnlyList<string>? windows, string folder) =>
        (script ?? []).Concat(windows ?? []).Distinct(StringComparer.Ordinal)
            .Select(part => InPart(part, folder) is { } path ? Problem(what, part, path, folder) : null).OfType<string>();

    /// <summary>The full path of a file that the manifest names by its path in the package.</summary>
    /// <param name="what">The field, for the error.</param>
    /// <exception cref="AiflowError">It is outside the package or not there.</exception>
    public static string FileOf(string what, string file, string folder)
    {
        var path = Full(file, folder);
        return Problem(what, file, path, folder) is { } problem ? throw new AiflowError(problem)
            : File.Exists(path) ? path
            : throw new AiflowError(L($"{what}: это не файл: {file}", $"{what}: it is not a file: {file}"));
    }

    private static string? Problem(string what, string shown, string path, string folder)
    {
        var root = Root(folder);
        return path != root && !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? L($"{what}: путь ведёт из пакета наружу: {shown}", $"{what}: the path leads out of the package: {shown}")
            : Path.Exists(path) ? null
            : L($"{what}: в пакете нет {shown}", $"{what}: the package has no {shown}");
    }

    private static string Root(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    // both slashes separate on every system
    private static string Full(string inside, string folder) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Root(folder), inside.Replace('\\', '/'))));

    // the path that this part of a script names, or null
    private static string? InPart(string part, string folder)
    {
        var at = part.IndexOf(Package, StringComparison.Ordinal);
        return at < 0 ? null : Full(part[(at + Package.Length)..].Replace('\\', '/').TrimStart('/'), folder);
    }

    [GeneratedRegex(@"\A[A-Za-z]:[/\\]")]
    private static partial Regex FullWindowsPath();
}
