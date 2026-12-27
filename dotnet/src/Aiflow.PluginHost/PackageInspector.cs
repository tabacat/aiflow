using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>What the check of a package found: why it cannot be installed, and what its code reaches by itself.</summary>
public sealed record PackageFindings(IReadOnlyList<string> Problems, IReadOnlyList<string> Touches);

/// <summary>
/// The check of an unpacked package before the consent of the user. It reads the tables of every DLL and loads none, so
/// nothing of the plugin runs. It tells the author about a missing right early; it is no barrier for hostile code.
/// </summary>
public static class PackageInspector
{
    /// <summary>What <see cref="PackageFindings.Touches"/> can have, in this order.</summary>
    private static readonly string[] AllTouches = ["network", "files", "processes", "native"];

    private static readonly HashSet<string> FileTypes = new(StringComparer.Ordinal)
    {
        "File", "Directory", "FileInfo", "DirectoryInfo", "FileStream", "FileSystemWatcher", "DriveInfo", "RandomAccess",
    };

    public static PackageFindings Inspect(string folder, PluginManifest manifest, PluginRights rights)
    {
        var problems = new List<string>();
        var touches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var right in manifest.Rights.Where(r => rights.Find(r) is null))
        {
            problems.Add(L($"этот aiflow не знает права «{right}»: обновите aiflow", $"this aiflow does not know the right \"{right}\": update aiflow"));
        }

        problems.AddRange(rights.TooNew(manifest.Api, manifest.Rights));
        if (!File.Exists(Path.Combine(folder, manifest.Entry)))
        {
            problems.Add(L($"в пакете нет {manifest.Entry} (entry)", $"the package has no {manifest.Entry} (entry)"));
        }

        if (NoPage(folder, manifest) is { } missing)
        {
            problems.Add(missing);
        }

        problems.AddRange(manifest.Tools.SelectMany(t => t.FileProblems(folder)));

        foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            InspectFile(path, Path.GetRelativePath(folder, path), manifest, rights, problems, touches);
        }

        return new PackageFindings([.. problems.Distinct(StringComparer.Ordinal)], [.. AllTouches.Where(touches.Contains)]);
    }

    /// <summary>The refusal of a package with the right to a tab and without its page, or null.</summary>
    internal static string? NoPage(string folder, PluginManifest manifest) =>
        !manifest.Rights.Contains(PluginRights.Tab) || File.Exists(Path.Combine(folder, TabServer.Folder, TabServer.Index))
            ? null
            : L($"у плагина право «{PluginRights.Tab}», а в пакете нет {TabServer.Folder}/{TabServer.Index}",
                $"the plugin has the right \"{PluginRights.Tab}\", and the package has no {TabServer.Folder}/{TabServer.Index}");

    private static void InspectFile(string path, string shown, PluginManifest manifest, PluginRights rights, List<string> problems,
        HashSet<string> touches)
    {
        if (PluginRights.IsContract(Path.GetFileNameWithoutExtension(path)) && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add(ContractInside(shown));
            return;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> head = stackalloc byte[4];
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        if (read == 4 && head.SequenceEqual("\u007fELF"u8))
        {
            touches.Add("native");
            return;
        }

        if (read < 2 || head[0] != 'M' || head[1] != 'Z')
        {
            return; // not a program or a library
        }

        stream.Position = 0;
        try
        {
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
            {
                touches.Add("native");
                return;
            }

            var metadata = pe.GetMetadataReader();
            if (metadata.IsAssembly && PluginRights.IsContract(metadata.GetString(metadata.GetAssemblyDefinition().Name)))
            {
                problems.Add(ContractInside(shown));
                return;
            }

            References(metadata, shown, manifest, rights, problems);
            Reach(metadata, touches);
        }
        catch (BadImageFormatException)
        {
            problems.Add(L($"файл {shown} повреждён", $"the file {shown} is damaged"));
        }
    }

    private static string ContractInside(string shown) =>
        L($"в пакете лежит {shown}: библиотеки API даёт aiflow, уберите её из пакета",
            $"the package has {shown}: aiflow gives the libraries of the API, take it out of the package");

    private static void References(MetadataReader metadata, string shown, PluginManifest manifest, PluginRights rights, List<string> problems)
    {
        foreach (var handle in metadata.AssemblyReferences)
        {
            var name = metadata.GetString(metadata.GetAssemblyReference(handle).Name);
            if (!PluginRights.IsContract(name) || name.Equals(PluginRights.BaseContract, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (rights.OfAssembly(name) is not { } right)
            {
                problems.Add(L($"{shown}: этот aiflow не знает библиотеки {name}, обновите aiflow",
                    $"{shown}: this aiflow does not know the library {name}, update aiflow"));
            }
            else if (!manifest.Rights.Contains(right.Name))
            {
                problems.Add($"{shown}: {PluginLoadContext.MissingRight(right)}");
            }
        }
    }

    private static void Reach(MetadataReader metadata, HashSet<string> touches)
    {
        foreach (var handle in metadata.TypeReferences)
        {
            var type = metadata.GetTypeReference(handle);
            var space = metadata.GetString(type.Namespace);
            var name = metadata.GetString(type.Name);
            if ((space == "System.Net" || space.StartsWith("System.Net.", StringComparison.Ordinal)
                    || space.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal))
                && name is not ("WebUtility" or "HttpStatusCode"))
            {
                touches.Add("network");
            }
            else if ((space == "System.IO" && FileTypes.Contains(name)) || (space == "System.IO.Compression" && name == "ZipFile"))
            {
                touches.Add("files");
            }
            else if (space == "System.Diagnostics" && name is "Process" or "ProcessStartInfo")
            {
                touches.Add("processes");
            }
            else if (space == "System.Runtime.InteropServices" && name == "NativeLibrary")
            {
                touches.Add("native");
            }
        }

        if (metadata.MethodDefinitions.Any(m => metadata.GetMethodDefinition(m).Attributes.HasFlag(MethodAttributes.PinvokeImpl)))
        {
            touches.Add("native");
        }
    }
}
