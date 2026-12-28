using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.PluginHost;
using Aiflow.Service.Plugins;

namespace Aiflow.Service.Tests;

/// <summary>The names and descriptions in two languages in the catalog and in <c>plugins.json</c>.</summary>
public sealed class PluginTextFilesTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("aiflow-texts-").FullName;

    public void Dispose() => Directory.Delete(_home, recursive: true);

    [Fact]
    public void A_catalog_has_entries_with_both_forms()
    {
        var version = $$"""{"version":"1.0.0","api":"1.0","file":"a.zip","sha256":"{{new string('0', 64)}}"}""";
        var catalog = PluginCatalog.Parse($$"""
            {"schema":1,"plugins":[
              {"id":"acme","name":{"en":"Board","ru":"Доска"},"description":"Ideas","versions":[{{version}}]},
              {"id":"bell","name":"Bell","versions":[{{version}}]}]}
            """, github: false);

        Assert.Empty(catalog.Skipped);
        Assert.Equal([new PluginText("Board", "Доска"), new PluginText("Bell")], catalog.Plugins.Select(p => p.Name));
        Assert.Equal(new PluginText("Ideas"), catalog.Plugins[0].Description);
    }

    [Fact]
    public void Two_texts_survive_a_write_and_a_read_and_one_is_a_string()
    {
        var plugin = new InstalledPlugin("acme", new("Board", "Доска"), new("Ideas"), "1.0.0", PluginApi.Current, "Acme.dll", "f", "src", "sha",
            true, []);
        var store = new PluginStore(_home);
        store.Change(f => f.With(plugin));

        var read = Assert.Single(new PluginStore(_home).Read().Plugins);

        Assert.Equal((plugin.Name, plugin.Description), (read.Name, read.Description));
        Assert.Equal("Ideas", (string?)AiflowJson.Read(store.FilePath)!["plugins"]!["acme"]!["description"]);
    }

    [Fact]
    public void A_file_with_strings_is_written_back_as_it_was()
    {
        var store = new PluginStore(_home);
        AiflowJson.Write(store.FilePath, JsonNode.Parse("""
            {"schema":1,"sources":["src"],"plugins":{"acme":{"name":"Board","description":"","version":"1.0.0","api":"1.0",
              "entry":"Acme.dll","folder":"f","source":"src","sha256":"sha","enabled":true,"rights":[]}}}
            """));
        var before = File.ReadAllBytes(store.FilePath);

        store.Change(f => f);

        Assert.Equal(before, File.ReadAllBytes(store.FilePath));
    }
}
