using System.Reflection;
using Aiflow.Plugin;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>Loads the entry DLL of a package into a context of its own and makes its plugin.</summary>
public static class PluginLoader
{
    /// <exception cref="PluginLoadException">The DLL does not load, uses a contract without its right, or has no plugin.</exception>
    public static IAppPlugin Load(string folder, string entry, IEnumerable<string> granted, PluginRights rights)
    {
        try
        {
            var context = new PluginLoadContext(Path.Combine(Path.GetFullPath(folder), entry), granted, rights);
            var assembly = context.LoadFromAssemblyPath(Path.Combine(Path.GetFullPath(folder), entry));
            // a missing right is an error now, not when the code first comes to the contract
            foreach (var reference in assembly.GetReferencedAssemblies().Where(r => PluginRights.IsContract(r.Name ?? string.Empty)))
            {
                context.LoadFromAssemblyName(reference);
            }

            var types = assembly.GetExportedTypes().Where(t => t is { IsClass: true, IsAbstract: false } && t.IsAssignableTo(typeof(IAppPlugin))).ToList();
            if (types.Count != 1)
            {
                throw new PluginLoadException(L($"в {entry} должен быть один публичный класс с {nameof(IAppPlugin)}, а их {types.Count}",
                    $"{entry} must have one public class with {nameof(IAppPlugin)}, it has {types.Count}"));
            }

            return (IAppPlugin)Activator.CreateInstance(types[0])!;
        }
#pragma warning disable CA1031 // whatever the code of the plugin throws, the reason goes to the user
        catch (Exception e) when (e is not PluginLoadException)
#pragma warning restore CA1031
        {
            throw new PluginLoadException(PluginLoadException.TextOf(e), e);
        }
    }
}
