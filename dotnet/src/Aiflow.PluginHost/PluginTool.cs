using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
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
public sealed record PluginTool(string Name, string Description, bool Write, JsonObject? Input, bool Shared, int Timeout,
    IReadOnlyList<string>? Script, IReadOnlyList<string>? ScriptWindows)
{
    /// <summary>The largest number of tools of one plugin.</summary>
    public const int Most = 50;

    /// <summary>The largest text of the arguments of a call, in bytes.</summary>
    public const int MaxArguments = 256 * 1024;

    /// <summary>So many calls of one plugin run at the same time.</summary>
    public const int Parallel = 8;

    private const int MaxDescription = 1000;
    private const int MaxInput = 32 * 1024;
    private const int MaxTimeout = 300;
    private const int DefaultTimeout = 60;

    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The script on this system; null: a method.</summary>
    public IReadOnlyList<string>? Command => PackagePaths.Command(Script, ScriptWindows);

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

    /// <summary>What is wrong with the files of the scripts, for every system.</summary>
    internal IEnumerable<string> FileProblems(string folder) =>
        PackagePaths.Problems(L($"инструмент {Name}", $"the tool {Name}"), Script, ScriptWindows, folder);

    /// <summary>The tools of a manifest.</summary>
    /// <exception cref="AiflowError">A rule is broken: the text names the tool and the field.</exception>
    internal static IReadOnlyList<PluginTool> Parse(JsonNode? node, IReadOnlyList<string> rights) =>
        ManifestItem.List(node, "tools", Most, PluginRights.AgentsTools, rights, Parse);

    private static PluginTool Parse(ManifestItem item)
    {
        var description = JsonRead.AsString(item["description"])?.Trim();
        if (description is not { Length: > 0 and <= MaxDescription })
        {
            throw item.Wrong("description", $"текст до {MaxDescription} знаков: по нему модель выбирает инструмент",
                $"a text up to {MaxDescription} characters: the model selects the tool by it");
        }

        var access = JsonRead.AsString(item["access"]);
        if (access is not (AgentAccess.Read or AgentAccess.Write))
        {
            throw item.Wrong("access", "read (ничего не меняет) или write", "read (changes nothing) or write");
        }

        var input = item["input"] as JsonObject;
        if (item["input"] is not null
            && (JsonRead.AsString(input?["type"]) != "object" || Encoding.UTF8.GetByteCount(input!.ToJsonString(Readable)) > MaxInput))
        {
            throw item.Wrong("input", $"JSON Schema с \"type\": \"object\", до {MaxInput / 1024} КБ", $"a JSON Schema with \"type\": \"object\", up to {MaxInput / 1024} KB");
        }

        var shared = item["shared"]?.GetValueKind();
        if (shared is not (null or JsonValueKind.True or JsonValueKind.False))
        {
            throw item.Wrong("shared", "true или false", "true or false");
        }

        return new PluginTool(item.Name, description, access == AgentAccess.Write, input, shared == JsonValueKind.True,
            item.Whole("timeout", MaxTimeout, DefaultTimeout), item.Script("script"), item.Script("script_windows"));
    }
}
