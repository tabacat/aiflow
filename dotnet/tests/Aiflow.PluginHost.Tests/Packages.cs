using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json.Nodes;
using Aiflow.Testing;

namespace Aiflow.PluginHost.Tests;

/// <summary>A temporary folder for packages: the test plugin in it and small DLLs with the wanted references.</summary>
internal sealed class Packages : IDisposable
{
    public const string TestPlugin = "Aiflow.TestPlugin.dll";

    /// <summary>The rights in the manifest of the test plugin.</summary>
    public static readonly string[] Rights = ["secrets", "projects", "tasks.read", "tasks.create", "events", "notifications", "tab", "agents.tools", "agents", .. Critical];

    /// <summary>Those of <see cref="Rights"/> that need a tick of the user.</summary>
    public static string[] Critical => ["plans.approve", "paths.allow", "merge", "settings.security"];

    public string Dir { get; } = Directory.CreateTempSubdirectory("aiflow-packages-").FullName;

    /// <summary>The build output of the test plugin, of the same configuration as these tests.</summary>
    public static string Built
    {
        get
        {
            var output = new DirectoryInfo(AppContext.BaseDirectory); // .../bin/<configuration>/net10.0
            return Path.Combine(RepoPaths.Root, "dotnet", "tests", "Aiflow.TestPlugin", "bin", output.Parent!.Name, output.Name);
        }
    }

    public static PluginManifest Manifest(string entry, params string[] rights) =>
        new("acme", new("Acme"), new(string.Empty), "1.0.0", PluginApi.Current, entry, rights);

    /// <summary>A copy of the test plugin; <paramref name="manifest"/> changes its <c>plugin.json</c>.</summary>
    public string Copy(string name, Action<JsonObject>? manifest = null)
    {
        var folder = Path.Combine(Dir, name);
        foreach (var file in Directory.GetFiles(Built, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(folder, Path.GetRelativePath(Built, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }

        if (manifest is not null)
        {
            var path = Path.Combine(folder, PluginManifest.FileName);
            var json = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
            manifest(json);
            File.WriteAllText(path, json.ToJsonString());
        }

        return folder;
    }

    /// <summary>
    /// A DLL whose public class derives from or uses <paramref name="uses"/>: so its tables name their types and assemblies.
    /// </summary>
    public static void Emit(string folder, string assembly, params Type[] uses)
    {
        Directory.CreateDirectory(folder);
        var builder = new PersistedAssemblyBuilder(new AssemblyName(assembly), typeof(object).Assembly);
        var type = builder.DefineDynamicModule(assembly).DefineType("Acme.Code", TypeAttributes.Public | TypeAttributes.Class);
        foreach (var (used, i) in uses.Select((t, i) => (t, i)))
        {
            type.DefineField("f" + i, used, FieldAttributes.Public);
        }

        type.CreateType();
        builder.Save(Path.Combine(folder, assembly + ".dll"));
    }

    /// <summary>Gives a tool or a check of a manifest a script for this system, a file in <paramref name="folder"/>.</summary>
    public static JsonObject WithScript(JsonObject entry, string folder, string sh, string powershell)
    {
        var name = (string)entry["name"]!;
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(folder, name + ".ps1"),
                "[Console]::InputEncoding = [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false\n" + powershell);
            entry["script_windows"] = new JsonArray("powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", $"{{package}}/{name}.ps1");
        }
        else
        {
            File.WriteAllText(Path.Combine(folder, name + ".sh"), sh);
            entry["script"] = new JsonArray("sh", $"{{package}}/{name}.sh");
        }

        return entry;
    }

    public void Dispose() => TempDirs.Delete(Dir);
}
