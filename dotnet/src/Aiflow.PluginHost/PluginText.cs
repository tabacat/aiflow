using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.PluginHost;

/// <summary>
/// The <c>name</c> or <c>description</c> of a plugin: one text for every language, or an English and a Russian one. In a file
/// it is a string or <c>{"en": …, "ru": …}</c>. The language is chosen when the text is shown, so keep this and not a string.
/// </summary>
/// <param name="Main">The English text, or the only one of the field.</param>
/// <param name="Russian">The Russian text beside the English one; null: there is one text.</param>
public sealed record PluginText(string Main, string? Russian = null)
{
    private const int MaxLength = 300;

    /// <summary>The text in the language of aiflow.</summary>
    public string Current => In(Lang.Current);

    /// <summary>The text of a field. A value that is no text is as absent; <paramref name="fallback"/> when nothing is left.</summary>
    public static PluginText Read(JsonNode? node, string fallback)
    {
        if (node is not JsonObject texts)
        {
            return new PluginText(Line(node) ?? fallback);
        }

        var (english, russian) = (Line(texts[Lang.English]), Line(texts[Lang.Russian]));
        return english is not null && russian is not null ? new PluginText(english, russian) : new PluginText(english ?? russian ?? fallback);
    }

    /// <summary>The text in <paramref name="language"/>, else the English one, else the one that there is.</summary>
    public string In(string language) => language == Lang.Russian && Russian is not null ? Russian : Main;

    /// <summary>The value for a file: one text stays a string, as aiflow wrote it before.</summary>
    public JsonNode Json() => Russian is null
        ? JsonValue.Create(Main)
        : new JsonObject { [Lang.English] = Main, [Lang.Russian] = Russian };

    // on one line and not too long; null: there is no text
    private static string? Line(JsonNode? node)
    {
        var line = string.Join(' ', (JsonRead.AsString(node) ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length == 0 ? null : line.Length > MaxLength ? line[..MaxLength] : line;
    }
}
