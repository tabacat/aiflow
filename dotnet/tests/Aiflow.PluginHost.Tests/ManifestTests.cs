using Aiflow.Core;

namespace Aiflow.PluginHost.Tests;

public sealed class ManifestTests
{
    private const string Good = """{"id":"acme-board","version":"1.2.0","api":"1.0","entry":"Acme.dll","rights":["secrets","secrets"]}""";

    [Fact]
    public void Reads_a_manifest_and_fills_what_is_optional()
    {
        var manifest = PluginManifest.Parse(Good);

        Assert.Equal(("acme-board", "acme-board", string.Empty, "1.2.0", new PluginApi(1, 0), "Acme.dll"),
            (manifest.Id, manifest.Name, manifest.Description, manifest.Version, manifest.Api, manifest.Entry));
        Assert.Equal(["secrets"], manifest.Rights);
    }

    [Theory]
    [InlineData("\"acme-board\"", "\"../up\"", "id")]
    [InlineData("\"acme-board\"", "\"Acme\"", "id")]
    [InlineData("\"acme-board\"", "\"com1\"", "id")]
    [InlineData("\"1.2.0\"", "\"1.2/3\"", "version")]
    [InlineData("\"1.2.0\"", "\"1.2.0-..\"", "version")]
    [InlineData("\"1.0\"", "1", "api")]
    [InlineData("\"Acme.dll\"", "\"lib/Acme.dll\"", "entry")]
    [InlineData("\"Acme.dll\"", "\"Acme.exe\"", "entry")]
    [InlineData("[\"secrets\",\"secrets\"]", "\"secrets\"", "rights")]
    public void A_broken_field_is_named(string from, string to, string field)
    {
        var error = Assert.Throws<AiflowError>(() => PluginManifest.Parse(Good.Replace(from, to, StringComparison.Ordinal)));

        Assert.StartsWith($"plugin.json: {field} ", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1.0", null)]
    [InlineData("1.2", null)]
    [InlineData("1.3", "aiflow")]
    [InlineData("2.0", "aiflow")]
    [InlineData("0.9", "plugin")]
    public void The_api_version_says_which_side_to_update(string api, string? update)
    {
        Assert.True(PluginApi.TryParse(api, out var version));

        var problem = version.Problem(new PluginApi(1, 2));

        if (update is null)
        {
            Assert.Null(problem);
            return;
        }

        var updateAiflow = problem!.Contains("Обновите aiflow", StringComparison.Ordinal) || problem.Contains("Update aiflow", StringComparison.Ordinal);
        Assert.Equal(update == "aiflow", updateAiflow);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("1.0.0")]
    [InlineData("1.x")]
    [InlineData("-1.0")]
    [InlineData(null)]
    public void Not_an_api_version(string? text) => Assert.False(PluginApi.TryParse(text, out _));

    [Fact]
    public void The_contracts_have_the_version_of_the_api_and_not_of_the_app()
    {
        foreach (var contract in InspectorTests.Contracts.Select(row => (Type)row[1]).Append(typeof(Plugin.IAppPlugin)))
        {
            Assert.Equal(new Version(PluginApi.Current.Major, 0, 0, 0), contract.Assembly.GetName().Version);
        }
    }
}
