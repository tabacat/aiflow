using System.Text.Json.Nodes;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>A check of the runs of the plugin's agents, one entry of <c>checks</c> in <c>plugin.json</c>.</summary>
/// <param name="Description">For the user.</param>
/// <param name="Timeout">In seconds.</param>
/// <param name="Script">The program and its arguments; null: a method of the plugin.</param>
/// <param name="ScriptWindows">The same for Windows, when it differs.</param>
public sealed record PluginAgentCheck(string Name, PluginText Description, int Timeout, IReadOnlyList<string>? Script, IReadOnlyList<string>? ScriptWindows)
{
    /// <summary>The largest number of checks of one plugin.</summary>
    public const int Most = 50;

    /// <summary>So many checks of one plugin run at the same time, beside its tools.</summary>
    public const int Parallel = 8;

    private const int MaxTimeout = 600;
    private const int DefaultTimeout = 60;

    /// <summary>The script on this system; null: a method.</summary>
    public IReadOnlyList<string>? Command => PackagePaths.Command(Script, ScriptWindows);

    /// <summary>The reason when the time limit is over.</summary>
    public string TimedOut => L($"проверка {Name} не ответила за {Timeout} с и остановлена", $"the check {Name} did not answer in {Timeout} s and was stopped");

    /// <summary>What is wrong with the files of the scripts, for every system.</summary>
    internal IEnumerable<string> FileProblems(string folder) =>
        PackagePaths.Problems(L($"проверка {Name}", $"the check {Name}"), Script, ScriptWindows, folder);

    /// <summary>The checks of a manifest.</summary>
    /// <exception cref="Core.AiflowError">A rule is broken: the text names the check and the field.</exception>
    internal static IReadOnlyList<PluginAgentCheck> Parse(JsonNode? node, IReadOnlyList<string> rights) =>
        ManifestItem.List(node, "checks", Most, PluginRights.Agents, rights, item => new PluginAgentCheck(item.Name, item.Text("description"),
            item.Whole("timeout", MaxTimeout, DefaultTimeout), item.Script("script"), item.Script("script_windows")));
}
