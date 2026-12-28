using System.Text.Json.Nodes;

namespace Aiflow.PluginHost.Tests;

public sealed class PluginTextTests
{
    private static PluginText Read(string json) => PluginText.Read(JsonNode.Parse(json), "acme");

    [Theory]
    [InlineData("\"Board\"", "Board", "Board")]
    [InlineData("""{"en":"Board","ru":"Доска"}""", "Board", "Доска")]
    [InlineData("""{"ru":"Доска","en":"Board","de":"Brett"}""", "Board", "Доска")]
    [InlineData("""{"en":"Board"}""", "Board", "Board")]
    [InlineData("""{"ru":"Доска"}""", "Доска", "Доска")]
    [InlineData("""{"en":" ","ru":"Доска"}""", "Доска", "Доска")]
    [InlineData("""{"en":"Board","ru":7}""", "Board", "Board")]
    [InlineData("""{"de":"Brett"}""", "acme", "acme")]
    [InlineData("""{"en":"","ru":null}""", "acme", "acme")]
    [InlineData("{}", "acme", "acme")]
    [InlineData("\" \"", "acme", "acme")]
    [InlineData("7", "acme", "acme")]
    [InlineData("[\"Board\"]", "acme", "acme")]
    public void The_text_in_each_language(string json, string english, string russian)
    {
        var text = Read(json);

        Assert.Equal((english, russian), (text.In("en"), text.In("ru")));
    }

    [Fact]
    public void Each_text_is_one_line_and_not_too_long()
    {
        var text = Read($$"""{"en":"  A\n  board  ","ru":"{{new string('я', 400)}}"}""");

        Assert.Equal(("A board", new string('я', 300)), (text.In("en"), text.In("ru")));
    }

    [Theory]
    [InlineData("\"Board\"")]
    [InlineData("""{"en":"Board","ru":"Доска"}""")]
    public void A_file_gets_the_form_that_it_had(string json) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), Read(json).Json()));

    [Fact]
    public void A_file_gets_a_string_for_one_text() => Assert.Equal("Доска", (string?)Read("""{"ru":"Доска"}""").Json());
}
