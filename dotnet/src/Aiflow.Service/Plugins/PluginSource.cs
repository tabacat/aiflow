using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Core;
using Aiflow.PluginHost;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>
/// A source of plugins: a GitHub repository (<c>github:&lt;owner&gt;/&lt;repo&gt;[@ref]</c>, read through <c>gh</c>, so a private
/// one works too), the https address of a catalog, or a folder with a catalog or with one unpacked plugin.
/// </summary>
public abstract partial class PluginSource
{
    public const long MaxCatalog = 4 * 1024 * 1024;
    public const long MaxPackage = 100 * 1024 * 1024;

    /// <summary>The address as the settings keep and show it.</summary>
    public required string Address { get; init; }

    /// <summary><c>github</c>, <c>url</c> or <c>folder</c>.</summary>
    public abstract string Kind { get; }

    public static bool IsHttps(string text) =>
        text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Host.Length > 0;

    /// <summary>The source of an address of the user.</summary>
    /// <exception cref="AiflowError">It is no address of a source.</exception>
    public static PluginSource Of(string address, ServiceSeams seams, string home)
    {
        var text = address.Trim();
        if (text.StartsWith("github:", StringComparison.OrdinalIgnoreCase))
        {
            var match = GithubText().Match(text);
            return match.Success
                ? new GithubSource(seams, home, match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value) { Address = "github:" + text[7..] }
                : throw new AiflowError(L("репозиторий — github:владелец/имя или github:владелец/имя@ветка", "a repository is github:owner/name or github:owner/name@branch"));
        }

        if (IsHttps(text))
        {
            return new HttpSource(seams, new Uri(text)) { Address = text };
        }

        if (text.Contains("://", StringComparison.Ordinal))
        {
            throw new AiflowError(L("ссылка должна начинаться с https://", "a link has to start with https://"));
        }

        if (!Path.IsPathFullyQualified(text))
        {
            throw new AiflowError(L("папке нужен полный путь", "a folder needs its full path"));
        }

        return new FolderSource { Address = Path.TrimEndingDirectorySeparator(Path.GetFullPath(text)) };
    }

    /// <summary>What the source offers now.</summary>
    /// <exception cref="AiflowError">It cannot be read.</exception>
    public virtual PluginCatalog Catalog() =>
        PluginCatalog.Parse(Encoding.UTF8.GetString(Read(PluginCatalog.FileName, MaxCatalog)).TrimStart('\uFEFF'), github: Kind == "github");

    /// <summary>Puts the package of a version into the file <paramref name="target"/>.</summary>
    /// <exception cref="AiflowError">There is none, it is too big, or the source cannot be read.</exception>
    public virtual void Download(CatalogVersion version, string target) => File.WriteAllBytes(target, Read(version.File!, MaxPackage));

    /// <summary>The bytes of a file of the source: an address from its catalog, or the catalog itself.</summary>
    protected abstract byte[] Read(string file, long limit);

    protected static AiflowError TooBig(string file, long limit) =>
        new(L($"{file}: больше {limit / 1024 / 1024} МБ", $"{file}: more than {limit / 1024 / 1024} MB"));

    /// <summary>The bytes of an https address; the redirects go only to https too.</summary>
    protected static byte[] Get(ServiceSeams seams, Uri address, long limit)
    {
        try
        {
            // the handler of the seam follows no redirect by itself
            using var http = new HttpClient(seams.PluginHttp()) { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("aiflow");
            for (var hop = 0; hop <= 5; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                using var answer = http.Send(request, HttpCompletionOption.ResponseHeadersRead);
                if ((int)answer.StatusCode is >= 300 and < 400 && answer.Headers.Location is { } next)
                {
                    address = new Uri(address, next);
                    if (address.Scheme != Uri.UriSchemeHttps)
                    {
                        throw new AiflowError(L($"{address}: переадресация не на https", $"{address}: the redirect is not to https"));
                    }

                    continue;
                }

                if (answer.StatusCode != HttpStatusCode.OK)
                {
                    throw new AiflowError(L($"{address}: ответ {(int)answer.StatusCode}", $"{address}: the answer is {(int)answer.StatusCode}"));
                }

                using var body = answer.Content.ReadAsStream();
                return ReadAll(body, limit, address.ToString());
            }

            throw new AiflowError(L($"{address}: слишком много переадресаций", $"{address}: too many redirects"));
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            throw new AiflowError($"{address}: {e.Message}");
        }
    }

    /// <summary>All bytes of a stream, no more than <paramref name="limit"/>.</summary>
    protected static byte[] ReadAll(Stream stream, long limit, string shown)
    {
        using var all = new MemoryStream();
        var buffer = new byte[81920];
        while (stream.Read(buffer) is var n and > 0)
        {
            all.Write(buffer, 0, n);
            if (all.Length > limit)
            {
                throw TooBig(shown, limit);
            }
        }

        return all.ToArray();
    }

    [GeneratedRegex(@"\Agithub:([A-Za-z0-9][A-Za-z0-9-]{0,38})/([A-Za-z0-9._-]{1,100})(?:@([A-Za-z0-9._/+-]{1,200}))?\z", RegexOptions.IgnoreCase)]
    private static partial Regex GithubText();
}

/// <summary>The https address of <c>index.json</c>; the files of the packages lie by it or have addresses of their own.</summary>
internal sealed class HttpSource(ServiceSeams seams, Uri catalog) : PluginSource
{
    public override string Kind => "url";

    protected override byte[] Read(string file, long limit) =>
        Get(seams, file == PluginCatalog.FileName ? catalog : new Uri(catalog, file), limit);
}

/// <summary>A GitHub repository through <c>gh</c> with the account the user is signed in with.</summary>
internal sealed class GithubSource(ServiceSeams seams, string home, string owner, string repo, string reference) : PluginSource
{
    private const int Timeout = 600;

    public override string Kind => "github";

    protected override byte[] Read(string file, long limit)
    {
        if (IsHttps(file))
        {
            return Get(seams, new Uri(file), limit);
        }

        if (!PluginCatalog.IsRelease(file, out var tag, out var asset))
        {
            var path = string.Join('/', file.Split('/').Select(Uri.EscapeDataString));
            return Api($"contents/{path}" + (reference.Length > 0 ? $"?ref={Uri.EscapeDataString(reference)}" : string.Empty), "application/vnd.github.raw", limit, file);
        }

        var release = AiflowJson.TryParse(Encoding.UTF8.GetString(Api($"releases/tags/{Uri.EscapeDataString(tag)}", "application/vnd.github+json", MaxCatalog, file)), out var node)
            ? node as JsonObject : null;
        var found = (release?["assets"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(a => JsonRead.AsString(a["name"]) == asset);
        if (JsonRead.Int(found?["id"]) is not { } id)
        {
            throw new AiflowError(L($"в релизе {tag} нет файла {asset}", $"the release {tag} has no file {asset}"));
        }

        if (JsonRead.Int(found!["size"]) > limit)
        {
            throw TooBig(asset, limit);
        }

        return Api($"releases/assets/{id}", "application/octet-stream", limit, file);
    }

    private byte[] Api(string path, string accept, long limit, string shown)
    {
        ProcessResult answer;
        try
        {
            answer = seams.Run([seams.Which("gh") ?? "gh", "api", $"repos/{owner}/{repo}/{path}", "-H", $"Accept: {accept}"], home, Timeout, null);
        }
        catch (AiflowError e)
        {
            throw new AiflowError(L($"gh: {e.Message}. Установите gh и войдите: gh auth login.", $"gh: {e.Message}. Install gh and sign in: gh auth login."));
        }

        if (answer.ExitCode != 0)
        {
            var why = answer.Stderr.Trim().Split('\n')[0];
            throw new AiflowError(why.Contains("404", StringComparison.Ordinal)
                ? L($"{shown}: нет такого файла в {owner}/{repo} или нет доступа; для приватного репозитория войдите: gh auth login",
                    $"{shown}: there is no such file in {owner}/{repo}, or no access; for a private repository sign in: gh auth login")
                : $"gh: {why}");
        }

        var bytes = answer.StdoutBytes ?? Encoding.UTF8.GetBytes(answer.Stdout);
        return bytes.Length > limit ? throw TooBig(shown, limit) : bytes;
    }
}

/// <summary>A folder: with <c>index.json</c> a catalog, with <c>plugin.json</c> one unpacked plugin of its author.</summary>
internal sealed class FolderSource : PluginSource
{
    public override string Kind => "folder";

    public override PluginCatalog Catalog()
    {
        if (File.Exists(Path.Combine(Address, PluginCatalog.FileName)) || !File.Exists(Path.Combine(Address, PluginManifest.FileName)))
        {
            return base.Catalog();
        }

        var manifest = PluginManifest.Read(Address);
        return new PluginCatalog([new CatalogPlugin(manifest.Id, manifest.Name, manifest.Description,
            [new CatalogVersion(manifest.Version, manifest.Api, null, null, PluginPackages.HashFolder(Address))])], []);
    }

    protected override byte[] Read(string file, long limit)
    {
        if (IsHttps(file))
        {
            throw new AiflowError(L($"{file}: пакеты папки лежат в ней же", $"{file}: the packages of a folder lie in it"));
        }

        var path = Path.Combine(Address, file);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ReadAll(stream, limit, path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new AiflowError(L($"нет файла {path}", $"there is no file {path}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new AiflowError($"{path}: {e.Message}");
        }
    }
}
