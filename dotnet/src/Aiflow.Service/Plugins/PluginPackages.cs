using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Aiflow.Core;
using Aiflow.PluginHost;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>A package that is downloaded, unpacked and checked, and waits for the consent of the user.</summary>
/// <param name="Token">Names it in the install; the install takes exactly this package.</param>
/// <param name="Folder">Its files.</param>
public sealed record PreparedPackage(string Token, PluginManifest Manifest, string Source, string Sha256, string Folder, IReadOnlyList<string> Touches);

/// <summary>Gets a package into <c>.prepared/&lt;token&gt;/</c> and checks it. No code of the package runs here.</summary>
public static class PluginPackages
{
    public const long MaxUnpacked = 300 * 1024 * 1024;

    private const int MaxFiles = 10_000;

    /// <exception cref="AiflowError">The package is not the one of the catalog, or it breaks a rule: the text says which.</exception>
    public static PreparedPackage Prepare(PluginSource source, CatalogPlugin plugin, CatalogVersion version, string root, PluginRights rights,
        long maxUnpacked = MaxUnpacked)
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var place = Path.Combine(root, token);
        var files = Path.Combine(place, "files");
        var ready = false;
        try
        {
            Directory.CreateDirectory(files);
            string sha;
            if (version.File is null)
            {
                CopyFolder(source.Address, files, maxUnpacked);
                sha = HashFolder(files);
            }
            else
            {
                var zip = Path.Combine(place, "package.zip");
                source.Download(version, zip);
                sha = HashFile(zip);
                if (sha != version.Sha256)
                {
                    throw new AiflowError(L($"SHA-256 пакета не совпадает с каталогом: {sha}, в каталоге {version.Sha256}",
                        $"the SHA-256 of the package differs from the catalog: {sha}, the catalog has {version.Sha256}"));
                }

                Unpack(zip, files, maxUnpacked);
                File.Delete(zip);
            }

            var manifest = PluginManifest.Read(files);
            if (manifest.Id != plugin.Id || manifest.Version != version.Version)
            {
                throw new AiflowError(L($"в пакете {manifest.Id} {manifest.Version}, а в каталоге {plugin.Id} {version.Version}",
                    $"the package is {manifest.Id} {manifest.Version}, the catalog has {plugin.Id} {version.Version}"));
            }

            if (manifest.Api.Problem(PluginApi.Current) is { } old)
            {
                throw new AiflowError(old);
            }

            var findings = PackageInspector.Inspect(files, manifest, rights);
            if (findings.Problems.Count > 0)
            {
                throw new AiflowError(string.Join("; ", findings.Problems));
            }

            ready = true;
            return new PreparedPackage(token, manifest, source.Address, sha, files, findings.Touches);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            throw new AiflowError(L($"пакет не распакован: {e.Message}", $"the package is not unpacked: {e.Message}"));
        }
        finally
        {
            if (!ready)
            {
                Delete(place);
            }
        }
    }

    /// <summary>The hash of all files of a folder with their paths: for the unpacked plugin of an author.</summary>
    public static string HashFolder(string folder)
    {
        try
        {
            using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var (path, relative) in FilesOf(folder))
            {
                all.AppendData(Encoding.UTF8.GetBytes(relative + "\n" + HashFile(path) + "\n"));
            }

            return Convert.ToHexStringLower(all.GetHashAndReset());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new AiflowError(e.Message);
        }
    }

    /// <summary>
    /// Deletes a folder. Files that were in use a moment ago (a stopped plugin, a virus scanner) get two seconds; what is still
    /// in use then stays, and the next start of the service deletes it.
    /// </summary>
    public static void Delete(string folder)
    {
        for (var attempt = 0; attempt <= 20 && Directory.Exists(folder); attempt++)
        {
            if (attempt > 0)
            {
                Thread.Sleep(100);
            }

            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static IEnumerable<(string Path, string Relative)> FilesOf(string folder)
    {
        var files = Directory.EnumerateFiles(folder, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint, // a link could lead anywhere
        }).Take(MaxFiles + 1).Select(p => (p, Path.GetRelativePath(folder, p).Replace('\\', '/'))).OrderBy(p => p.Item2, StringComparer.Ordinal).ToList();
        return files.Count <= MaxFiles ? files : throw new AiflowError(TooMany());
    }

    private static void CopyFolder(string from, string to, long limit)
    {
        var left = limit;
        foreach (var (path, relative) in FilesOf(from))
        {
            var target = Path.Combine(to, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            left = Copy(input, target, left, limit);
        }
    }

    private static void Unpack(string zip, string folder, long limit)
    {
        using var archive = ZipFile.OpenRead(zip);
        if (archive.Entries.Count > MaxFiles)
        {
            throw new AiflowError(TooMany());
        }

        var left = limit;
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/').TrimEnd('/');
            if (!PluginCatalog.IsRelativePath(name))
            {
                throw new AiflowError(L($"путь в пакете ведёт наружу: {entry.FullName}", $"a path in the package leads outside: {entry.FullName}"));
            }

            var target = Path.Combine(folder, name);
            if (entry.Name.Length == 0)
            {
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            left = Copy(input, target, left, limit);
        }
    }

    /// <summary>Copies the bytes that there are, not those that the archive promises; → how many are left.</summary>
    private static long Copy(Stream input, string target, long left, long limit)
    {
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
        var buffer = new byte[81920];
        while (input.Read(buffer) is var n and > 0)
        {
            left -= n;
            if (left < 0)
            {
                throw new AiflowError(L($"файлы пакета больше {limit / 1024 / 1024} МБ", $"the files of the package are more than {limit / 1024 / 1024} MB"));
            }

            output.Write(buffer, 0, n);
        }

        return left;
    }

    private static string TooMany() => L($"в пакете больше {MaxFiles} файлов", $"the package has more than {MaxFiles} files");
}
