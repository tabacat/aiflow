using System.Reflection;
using System.Runtime.Loader;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>The plugin cannot be loaded as it is: another try gives the same.</summary>
public sealed class PluginLoadException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>
    /// The text for a person. The runtime wraps a refusal of <see cref="PluginLoadContext"/> into its own exception, whose
    /// text can be empty: the refusal inside is what counts.
    /// </summary>
    public static string TextOf(Exception error)
    {
        for (var e = error; e is not null; e = e.InnerException)
        {
            if (e is PluginLoadException)
            {
                return e.Message;
            }
        }

        var cause = error.GetBaseException();
        return $"{cause.GetType().Name}: {cause.Message}";
    }
}

/// <summary>
/// Where the assemblies of a plugin come from. In this order: a contract (<see cref="PluginRights.IsContract"/>) from the app,
/// only with its right; the files of the package; .NET from the app. All assemblies of the app lie in one bundle, and what
/// this context does not find is looked for there: so every refusal is an exception, never null.
/// </summary>
public sealed class PluginLoadContext : AssemblyLoadContext
{
    private static readonly Lazy<HashSet<string>> Framework = new(ReadFramework);

    private readonly string _folder;
    private readonly PluginRights _rights;
    private readonly HashSet<string> _granted;
    private readonly AssemblyDependencyResolver _resolver;

    public PluginLoadContext(string entry, IEnumerable<string> granted, PluginRights rights)
        : base(Path.GetFileNameWithoutExtension(entry))
    {
        _folder = Path.GetDirectoryName(Path.GetFullPath(entry))!;
        _granted = new HashSet<string>(granted, StringComparer.Ordinal);
        _rights = rights;
        _resolver = new AssemblyDependencyResolver(entry);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var name = assemblyName.Name ?? string.Empty;
        if (PluginRights.IsContract(name))
        {
            return Contract(name);
        }

        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        if (path is null && string.IsNullOrEmpty(assemblyName.CultureName))
        {
            path = Path.Combine(_folder, name + ".dll"); // a library that deps.json does not name
        }

        if (path is not null && File.Exists(path))
        {
            return LoadFromAssemblyPath(path);
        }

        if (!string.IsNullOrEmpty(assemblyName.CultureName) || Framework.Value.Contains(name)
            || name.StartsWith("System.Private.", StringComparison.Ordinal))
        {
            return null; // the default context: .NET of the app (translations are asked for and may be missing)
        }

        throw new PluginLoadException(L($"в пакете нет библиотеки {name}", $"the package has no library {name}"));
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName) =>
        _resolver.ResolveUnmanagedDllToPath(unmanagedDllName) is { } path ? LoadUnmanagedDllFromPath(path) : 0;

    private Assembly Contract(string name)
    {
        if (!name.Equals(PluginRights.BaseContract, StringComparison.OrdinalIgnoreCase))
        {
            var right = _rights.OfAssembly(name)
                ?? throw new PluginLoadException(L($"этот aiflow не знает библиотеки {name}: обновите aiflow",
                    $"this aiflow does not know the library {name}: update aiflow"));
            if (!_granted.Contains(right.Name))
            {
                throw new PluginLoadException(MissingRight(right));
            }
        }

        // by the name alone: a plugin built with a newer minor asks for a version of the same major
        return Default.LoadFromAssemblyName(new AssemblyName(name));
    }

    /// <summary>The refusal of a contract without its right.</summary>
    internal static string MissingRight(PluginRight right) =>
        L($"плагин использует {right.Assembly} без права «{right.Name}»: его нет в rights файла {PluginManifest.FileName}",
            $"the plugin uses {right.Assembly} without the right \"{right.Name}\": it is not in rights of {PluginManifest.FileName}");

    private static HashSet<string> ReadFramework()
    {
        using var stream = typeof(PluginLoadContext).Assembly.GetManifestResourceStream("framework-assemblies.txt")
            ?? throw new InvalidOperationException("framework-assemblies.txt is not embedded");
        using var reader = new StreamReader(stream);
        return new HashSet<string>(reader.ReadToEnd().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
            StringComparer.OrdinalIgnoreCase);
    }
}
