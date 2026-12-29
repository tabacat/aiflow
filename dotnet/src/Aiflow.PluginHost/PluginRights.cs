namespace Aiflow.PluginHost;

/// <summary>
/// A right of a plugin: its name in <c>plugin.json</c>, the one contract assembly it opens, and whether it lets the plugin
/// decide in place of the user (such a right needs a consent of its own). <paramref name="Minor"/>: the minor of the API that
/// brought it.
/// </summary>
public sealed record PluginRight(string Name, string Assembly, bool Critical = false, int Minor = 0);

/// <summary>The rights this app knows. One right is one assembly.</summary>
public sealed class PluginRights(params IReadOnlyList<PluginRight> all)
{
    /// <summary>The contract that needs no right.</summary>
    public const string BaseContract = "Aiflow.Plugin";

    public const string Secrets = "secrets";

    public const string Projects = "projects";

    public const string TasksRead = "tasks.read";

    public const string TasksCreate = "tasks.create";

    public const string Events = "events";

    public const string Notifications = "notifications";

    public const string Tab = "tab";

    public const string PlansApprove = "plans.approve";

    public const string PathsAllow = "paths.allow";

    public const string Merge = "merge";

    public const string SettingsSecurity = "settings.security";

    public const string AgentsTools = "agents.tools";

    public const string Agents = "agents";

    public const string AgentsShared = "agents.shared";

    public const string Cli = "cli";

    /// <summary>
    /// The rights of this version. No right lets a plugin change plugins: the sources, the rights and the installs belong to
    /// the user.
    /// </summary>
    public static readonly PluginRights App = new(
        new PluginRight(Secrets, "Aiflow.Plugin.Secrets"),
        new PluginRight(Projects, "Aiflow.Plugin.Projects", Minor: 1),
        new PluginRight(TasksRead, "Aiflow.Plugin.Tasks", Minor: 1),
        new PluginRight(TasksCreate, "Aiflow.Plugin.Tasks.Create", Minor: 1),
        new PluginRight(Events, "Aiflow.Plugin.Events", Minor: 1),
        new PluginRight(Notifications, "Aiflow.Plugin.Notifications", Minor: 1),
        new PluginRight(Tab, "Aiflow.Plugin.Tab", Minor: 1),
        new PluginRight(PlansApprove, "Aiflow.Plugin.Plans.Approve", Critical: true, Minor: 3),
        new PluginRight(PathsAllow, "Aiflow.Plugin.Paths.Allow", Critical: true, Minor: 3),
        new PluginRight(Merge, "Aiflow.Plugin.Merge", Critical: true, Minor: 3),
        new PluginRight(SettingsSecurity, "Aiflow.Plugin.Settings.Security", Critical: true, Minor: 3),
        new PluginRight(AgentsTools, "Aiflow.Plugin.Agents.Tools", Minor: 2),
        new PluginRight(Agents, "Aiflow.Plugin.Agents", Minor: 4),
        new PluginRight(AgentsShared, "Aiflow.Plugin.Agents.Shared", Minor: 5),
        new PluginRight(Cli, "Aiflow.Plugin.Cli", Minor: 6));

    /// <summary>The refusal of a call without its right.</summary>
    public static string Refusal(string right) => Core.Lang.L($"у плагина нет права «{right}»", $"the plugin has no right \"{right}\"");

    /// <summary>The name is reserved for the contracts: they come from the app and only with their right.</summary>
    public static bool IsContract(string assembly) =>
        assembly.Equals(BaseContract, StringComparison.OrdinalIgnoreCase)
        || assembly.StartsWith(BaseContract + ".", StringComparison.OrdinalIgnoreCase);

    /// <summary>The right of this name, or null.</summary>
    public PluginRight? Find(string name) => all.FirstOrDefault(r => r.Name == name);

    /// <summary>The right that opens this contract, or null.</summary>
    public PluginRight? OfAssembly(string assembly) =>
        all.FirstOrDefault(r => r.Assembly.Equals(assembly, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Why a manifest cannot have its <paramref name="names"/> with this <paramref name="api"/>: an aiflow of that API does
    /// not know the right, so the plugin must ask for a newer one.
    /// </summary>
    public IEnumerable<string> TooNew(PluginApi api, IEnumerable<string> names) =>
        from name in names
        let right = Find(name)
        where right is not null && api.Minor < right.Minor
        let needed = new PluginApi(api.Major, right.Minor)
        select Core.Lang.L($"право «{name}» есть с API {needed}, а в {PluginManifest.FileName} указан {api}: поднимите api",
            $"the right \"{name}\" came with the API {needed}, {PluginManifest.FileName} has {api}: raise api");

    /// <summary>The critical ones of <paramref name="rights"/>, in their order.</summary>
    public IReadOnlyList<string> Critical(IEnumerable<string> rights) => [.. rights.Where(name => Find(name) is { Critical: true })];
}
