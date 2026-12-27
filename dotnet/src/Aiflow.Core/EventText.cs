using System.Text.RegularExpressions;

namespace Aiflow.Core;

/// <summary>The text of an event in a notification: of the desktop and of the server on a phone.</summary>
public static class EventText
{
    /// <summary>The longest text of a notification.</summary>
    public const int ShortMax = 120;

    private static readonly Regex QuestionHead = new(@"^\s*(#{1,6}\s*|[-*+]\s+|\d+[.)]\s+)?(\*\*|__)?[^.\n]{0,40}?(вопрос|question)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Fence = new(@"^\s*(```|~~~)", RegexOptions.CultureInvariant);
    private static readonly Regex Marker = new(@"^\s*(#{1,6}\s+|[-*+]\s+|\d+[.)]\s+|>\s?)", RegexOptions.CultureInvariant);
    private static readonly Regex MdLink = new(@"\[([^\]]*)\]\([^)]*\)", RegexOptions.CultureInvariant);
    private static readonly Regex Bold = new(@"(\*\*|__)(.+?)\1", RegexOptions.CultureInvariant);
    private static readonly Regex Italic = new(@"(?<![\w*])\*([^*\n]+)\*(?![\w*])|(?<!\w)_([^_\n]+)_(?!\w)", RegexOptions.CultureInvariant);
    private static readonly Regex Code = new(@"`([^`]*)`", RegexOptions.CultureInvariant);

    /// <summary>
    /// The short plain text of an event for a notification: only the head before the questions, without Markdown,
    /// the first paragraph, at most <see cref="ShortMax"/> characters (cut at a word, with an ellipsis).
    /// </summary>
    public static string Short(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n')
            .Where(l => !Fence.IsMatch(l)).ToList();
        var cut = lines.FindIndex(l => QuestionHead.IsMatch(l) || l.TrimEnd().EndsWith('?'));
        var head = cut < 0 ? lines : lines[..cut];
        var paragraph = new List<string>();
        foreach (var line in head.Select(Plain))
        {
            if (line.Length == 0)
            {
                if (paragraph.Count > 0)
                {
                    break;
                }

                continue;
            }

            paragraph.Add(line);
        }

        var text = paragraph.Count > 0 ? string.Join(' ', paragraph) : lines.Select(Plain).FirstOrDefault(l => l.Length > 0) ?? string.Empty;
        return Truncate(text);
    }

    private static string Plain(string line)
    {
        var s = Marker.Replace(line, string.Empty, 1);
        s = MdLink.Replace(s, "$1");
        s = Bold.Replace(s, "$2");
        s = Italic.Replace(s, m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        return Code.Replace(s, "$1").Trim();
    }

    private static string Truncate(string text)
    {
        if (text.Length <= ShortMax)
        {
            return text;
        }

        var cut = text[..(ShortMax - 1)];
        var space = cut.LastIndexOf(' ');
        return (space > ShortMax / 2 ? cut[..space] : cut).TrimEnd() + "…";
    }
}
