namespace Aiflow.PluginHost;

/// <summary>
/// A right of a plugin: its name in <c>plugin.json</c>, the one contract assembly it opens, and whether it lets the plugin
/// decide in place of the user (such a right needs a consent of its own).
/// </summary>
public sealed record PluginRight(string Name, string Assembly, bool Critical = false);

/// <summary>The rights this app knows. One right is one assembly.</summary>
public sealed class PluginRights(params IReadOnlyList<PluginRight> all)
{
    /// <summary>The contract that needs no right.</summary>
    public const string BaseContract = "Aiflow.Plugin";

    public const string Secrets = "secrets";

    public const string Tab = "tab";

    /// <summary>
    /// The rights of this version. No right lets a plugin change plugins: the sources, the rights and the installs belong to
    /// the user.
    /// </summary>
    public static readonly PluginRights App = new(new PluginRight(Secrets, "Aiflow.Plugin.Secrets"), new PluginRight(Tab, "Aiflow.Plugin.Tab"));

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

    /// <summary>The critical ones of <paramref name="rights"/>, in their order.</summary>
    public IReadOnlyList<string> Critical(IEnumerable<string> rights) => [.. rights.Where(name => Find(name) is { Critical: true })];
}
