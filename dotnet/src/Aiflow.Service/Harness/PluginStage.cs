using System.Text;
using Aiflow.Core;

namespace Aiflow.Service.Harness;

/// <summary>
/// Writes shared aiflow plugin assets (<c>AIFLOW.md</c> and <c>skills/**</c>) from the files built into the app into
/// <c>&lt;home&gt;/app/&lt;version&gt;/plugin/</c> for CLI app plugins. The folder is written again only when the stamp
/// <see cref="Stamp"/> does not match the app version.
/// </summary>
public static class PluginStage
{
    /// <summary>The stamp file: the app version that wrote the plugin assets.</summary>
    public const string Stamp = "aiflow-version";

    /// <summary>The version in the stamp of a plugin folder, or null when there is none.</summary>
    public static string? Version(string folder)
    {
        try
        {
            var path = Path.Combine(folder, Stamp);
            return File.Exists(path) && File.ReadAllText(path, Encoding.UTF8).Trim() is { Length: > 0 } v ? v : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The folder of the shared plugin assets (<c>AIFLOW.md</c> and <c>skills/**</c>) for app plugins.</summary>
    public static string SharedRoot(string home, string version) => Path.Combine(home, "app", version, "plugin");

    /// <summary>
    /// Writes shared aiflow plugin assets (<c>AIFLOW.md</c> and <c>skills/**</c>) into
    /// <c>&lt;home&gt;/app/&lt;version&gt;/plugin/</c> unless already stamped with <paramref name="version"/>.
    /// </summary>
    public static string StageShared(string home, string version)
    {
        var dir = SharedRoot(home, version);
        if (Version(dir) == version)
        {
            return dir;
        }

        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }

        foreach (var (name, relative) in AppFiles.PluginFiles("skills"))
        {
            Put(Path.Combine([dir, "skills", .. relative.Split('/')]), AppFiles.Text(name));
        }

        Put(Path.Combine(dir, "AIFLOW.md"), AppFiles.Text(AppFiles.PluginContext));
        Put(Path.Combine(dir, Stamp), version + "\n");
        return dir;
    }

    private static void Put(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }
}
