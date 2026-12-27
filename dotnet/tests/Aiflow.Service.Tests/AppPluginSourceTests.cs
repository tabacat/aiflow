using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.PluginHost;
using Aiflow.PluginHost.Tests;
using Aiflow.Service.Plugins;

namespace Aiflow.Service.Tests;

/// <summary>The sources of app plugins, their catalogs and the check of a package. No code of a plugin runs here.</summary>
public sealed class AppPluginSourceTests : ServiceCase
{
    private readonly FakeWeb _web = new();
    private readonly List<string> _calls = [];

    public AppPluginSourceTests()
        : base("en") => Seams = Seams with
        {
            PluginHttp = () => _web,
            Which = name => name == "gh" ? "gh" : null,
            Run = (cmd, _, _, _) => Github(cmd),
        };

    private Dictionary<string, byte[]> Repo { get; } = [];

    private string Error { get; set; } = "gh: Not Found (HTTP 404)";

    private string Prepared => Path.Combine(Home, "app-plugins", ".prepared");

    public override void Dispose()
    {
        _web.Dispose();
        base.Dispose();
    }

    /// <summary>The web by address: the bytes, or the address of a redirect.</summary>
    private sealed class FakeWeb : HttpMessageHandler
    {
        public Dictionary<string, object> Pages { get; } = [];

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Pages.GetValueOrDefault(request.RequestUri!.ToString()) switch
            {
                byte[] bytes => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) },
                string next => new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(next, UriKind.RelativeOrAbsolute) } },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));

        // a new client for each request takes it with itself
        protected override void Dispose(bool disposing)
        {
        }
    }

    private ProcessResult Github(IReadOnlyList<string> cmd)
    {
        Assert.Equal(["gh", "api"], cmd.Take(2));
        _calls.Add(cmd[2]);
        return Repo.TryGetValue(cmd[2], out var bytes)
            ? new ProcessResult(cmd, 0, string.Empty, string.Empty) { StdoutBytes = bytes }
            : new ProcessResult(cmd, 1, string.Empty, Error);
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string Manifest(string id = "acme", string version = "1.0.0", string rights = "") =>
        $$"""{"id":"{{id}}","version":"{{version}}","api":"1.0","entry":"Acme.dll","rights":[{{rights}}]}""";

    /// <summary>A zip with an entry DLL that uses <paramref name="uses"/>, and other entries by their raw names.</summary>
    private byte[] Zip(string manifest, Type[]? uses = null, params (string Name, byte[] Bytes)[] more)
    {
        var folder = Path.Combine(Project.Tmp, Guid.NewGuid().ToString("N"));
        Packages.Emit(folder, "Acme", uses ?? []);
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in more.Prepend(("Acme.dll", File.ReadAllBytes(Path.Combine(folder, "Acme.dll")))).Prepend(("plugin.json", Bytes(manifest))))
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(bytes);
            }
        }

        return stream.ToArray();
    }

    private static string Index(string file, string sha, string version = "1.0.0") =>
        $$"""{"schema":1,"plugins":[{"id":"acme","name":"Acme","versions":[{"version":"{{version}}","api":"1.0","file":"{{file}}","sha256":"{{sha}}"}]}]}""";

    private PluginSource Source(string address) => PluginSource.Of(address, Seams, Home);

    private PreparedPackage Prepare(string address, long max = PluginPackages.MaxUnpacked)
    {
        var source = Source(address);
        var plugin = Assert.Single(source.Catalog().Plugins);
        return PluginPackages.Prepare(source, plugin, plugin.Best("1.0.0")!, Prepared, PluginRights.App, max);
    }

    /// <summary>The refusal of a package of a folder catalog; nothing of it stays on the disk.</summary>
    private string Refused(byte[] zip, string? sha = null, long max = PluginPackages.MaxUnpacked)
    {
        var folder = FolderCatalog(zip, sha);
        var error = Assert.Throws<AiflowError>(() => Prepare(folder, max));
        Assert.Empty(Directory.GetDirectories(Prepared));
        return error.Message;
    }

    private string FolderCatalog(byte[] zip, string? sha = null)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Project.Tmp, "catalog", "packages")).Parent!.FullName;
        File.WriteAllBytes(Path.Combine(folder, "packages", "acme.zip"), zip);
        File.WriteAllText(Path.Combine(folder, "index.json"), Index("packages/acme.zip", sha ?? Sha(zip)));
        return folder;
    }

    [Theory]
    [InlineData("github:acme/plugins", "github")]
    [InlineData("github:acme/plugins@release/1.x", "github")]
    [InlineData("https://acme.example/index.json", "url")]
    public void Kinds_of_addresses(string address, string kind) => Assert.Equal(kind, Source(address).Kind);

    [Theory]
    [InlineData("http://acme.example/index.json")]
    [InlineData("github:acme")]
    [InlineData("github:acme/plugins/extra")]
    [InlineData("file://server/share")]
    [InlineData("plugins")]
    [InlineData("")]
    public void Not_a_source(string address) => Assert.Throws<AiflowError>(() => Source(address));

    [Fact]
    public void A_repository_is_read_at_its_branch_and_a_package_from_a_release()
    {
        var zip = Zip(Manifest());
        Repo["repos/acme/plugins/contents/index.json?ref=next"] = Bytes(Index("release:v1.0/acme.zip", Sha(zip)));
        Repo["repos/acme/plugins/releases/tags/v1.0"] = Bytes("""{"assets":[{"id":5,"name":"other.zip"},{"id":7,"name":"acme.zip","size":100}]}""");
        Repo["repos/acme/plugins/releases/assets/7"] = zip;

        var package = Prepare("github:acme/plugins@next");

        Assert.Equal(("acme", Sha(zip)), (package.Manifest.Id, package.Sha256));
        Assert.True(File.Exists(Path.Combine(package.Folder, "Acme.dll")));
    }

    [Fact]
    public void A_file_of_the_repository_is_a_package_too()
    {
        var zip = Zip(Manifest());
        Repo["repos/acme/plugins/contents/index.json"] = Bytes(Index("packages/acme.zip", Sha(zip)));
        Repo["repos/acme/plugins/contents/packages/acme.zip"] = zip;

        Assert.Equal("1.0.0", Prepare("github:acme/plugins").Manifest.Version);
    }

    [Fact]
    public void A_repository_without_access_says_how_to_sign_in()
    {
        Assert.Contains("gh auth login", Assert.Throws<AiflowError>(() => Source("github:acme/private").Catalog()).Message, StringComparison.Ordinal);

        Error = "error connecting to api.github.com\nmore";
        Assert.Equal("gh: error connecting to api.github.com", Assert.Throws<AiflowError>(() => Source("github:acme/private").Catalog()).Message);
        Assert.Equal(2, _calls.Count); // one call each: no retry of the same answer
    }

    [Fact]
    public void The_web_is_read_with_redirects_to_https_only()
    {
        var zip = Zip(Manifest());
        _web.Pages["https://acme.example/plugins/index.json"] = Bytes("\uFEFF" + Index("packages/acme.zip", Sha(zip)));
        _web.Pages["https://acme.example/plugins/packages/acme.zip"] = "https://cdn.example/acme.zip";
        _web.Pages["https://cdn.example/acme.zip"] = zip;
        Assert.Equal("acme", Prepare("https://acme.example/plugins/index.json").Manifest.Id);

        _web.Pages["https://acme.example/plugins/packages/acme.zip"] = "http://cdn.example/acme.zip";
        Assert.Contains("not to https", Assert.Throws<AiflowError>(() => Prepare("https://acme.example/plugins/index.json")).Message, StringComparison.Ordinal);

        _web.Pages["https://acme.example/plugins/packages/acme.zip"] = "/plugins/packages/acme.zip";
        Assert.Contains("too many", Assert.Throws<AiflowError>(() => Prepare("https://acme.example/plugins/index.json")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_catalog_without_end_is_not_read_to_the_end()
    {
        _web.Pages["https://acme.example/index.json"] = new byte[PluginSource.MaxCatalog + 1];

        Assert.Contains("more than 4 MB", Assert.Throws<AiflowError>(() => Source("https://acme.example/index.json").Catalog()).Message, StringComparison.Ordinal);
        Assert.Contains("404", Assert.Throws<AiflowError>(() => Source("https://acme.example/none.json").Catalog()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_folder_of_an_author_is_a_source_and_its_files_are_the_version()
    {
        var folder = Path.Combine(Project.Tmp, "dev");
        Packages.Emit(folder, "Acme");
        File.WriteAllText(Path.Combine(folder, "plugin.json"), Manifest());

        var before = Prepare(folder);
        File.WriteAllText(Path.Combine(folder, "page.html"), "<p>");
        var after = Assert.Single(Assert.Single(Source(folder).Catalog().Plugins).Versions);

        Assert.True(File.Exists(Path.Combine(folder, "Acme.dll")));
        Assert.NotEqual(before.Sha256, after.Sha256);
        Assert.Equal(Prepare(folder).Sha256, after.Sha256);
    }

    [Fact]
    public void A_folder_without_a_catalog_names_the_file() =>
        Assert.Contains("index.json", Assert.Throws<AiflowError>(() => Source(Project.Tmp).Catalog()).Message, StringComparison.Ordinal);

    [Fact]
    public void A_package_with_another_hash_is_refused() =>
        Assert.Contains("SHA-256", Refused(Zip(Manifest()), new string('0', 64)), StringComparison.Ordinal);

    [Fact]
    public void A_package_of_another_plugin_or_version_is_refused()
    {
        Assert.Contains("other 1.0.0", Refused(Zip(Manifest("other"))), StringComparison.Ordinal);
        Assert.Contains("acme 2.0.0", Refused(Zip(Manifest(version: "2.0.0"))), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("..\\evil.txt")]
    [InlineData("/evil.txt")]
    [InlineData("C:/evil.txt")]
    [InlineData("plugin.json:evil")]
    public void A_path_that_leads_outside_is_refused(string name)
    {
        Assert.Contains("outside", Refused(Zip(Manifest(), null, (name, [1]))), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Home, "evil.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_package_that_unpacks_without_end_is_refused() =>
        Assert.Contains("more than 1 MB", Refused(Zip(Manifest(), null, ("zeros.bin", new byte[2 << 20])), max: 1 << 20), StringComparison.Ordinal);

    [Fact]
    public void A_package_with_a_contract_or_more_than_its_rights_is_refused()
    {
        Assert.Contains("tasks.write", Refused(Zip(Manifest(rights: "\"tasks.write\""))), StringComparison.Ordinal);
        Assert.Contains("secrets", Refused(Zip(Manifest(), [typeof(Plugin.Secrets.ISecrets)])), StringComparison.Ordinal);
        var contract = File.ReadAllBytes(typeof(Plugin.IAppPlugin).Assembly.Location);
        Assert.Contains("Aiflow.Plugin.dll", Refused(Zip(Manifest(), null, ("lib/Aiflow.Plugin.dll", contract))), StringComparison.Ordinal);
    }

    [Fact]
    public void Not_a_zip_is_refused() => Assert.Contains("not unpacked", Refused(Bytes("not a zip")), StringComparison.Ordinal);

    [Fact]
    public void A_catalog_gives_its_good_entries_and_the_reasons_of_the_others()
    {
        var sha = new string('A', 64);
        var catalog = PluginCatalog.Parse($$"""
            {"schema":1,"plugins":[
              {"id":"acme","name":"Acme","versions":[
                {"version":"1.9.0","api":"1.0","file":"a.zip","sha256":"{{sha}}"},
                {"version":"1.10.0","api":"1.0","min_aiflow":"99.0.0","file":"b.zip","sha256":"{{sha}}"},
                {"version":"2.0.0","api":"2.0","file":"https://acme.example/c.zip","sha256":"{{sha}}"},
                {"version":"3.0.0","api":"1.0","file":"../d.zip","sha256":"{{sha}}"},
                {"version":"3.1.0","api":"1.0","file":"release:v1/d.zip","sha256":"{{sha}}"},
                {"version":"3.2.0","api":"1.0","file":"http://acme.example/d.zip","sha256":"{{sha}}"},
                {"version":"3.3.0","api":"1.0","file":"d.zip"}]},
              {"id":"acme","versions":[]},
              {"id":"../up","versions":[]},
              {"id":"empty","versions":[]},
              7]}
            """, github: false);

        var plugin = Assert.Single(catalog.Plugins);
        Assert.Equal(["2.0.0", "1.10.0", "1.9.0"], plugin.Versions.Select(v => v.Version));
        Assert.Equal("1.9.0", plugin.Best("1.0.0")!.Version);
        Assert.Equal("1.10.0", plugin.Best("99.0.0-5.gabcdef0")!.Version); // a pre-release of the wanted version
        Assert.Contains("99.0.0", plugin.Versions[1].Problem("1.0.0"), StringComparison.Ordinal);
        Assert.Equal(sha.ToLowerInvariant(), plugin.Versions[0].Sha256);
        Assert.Equal(8, catalog.Skipped.Count);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("""{"schema":2,"plugins":[]}""")]
    [InlineData("""{"schema":1}""")]
    public void Not_a_catalog(string text) => Assert.Throws<AiflowError>(() => PluginCatalog.Parse(text, github: true));
}
