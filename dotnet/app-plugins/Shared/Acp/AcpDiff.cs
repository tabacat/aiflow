using System.Text.Json.Nodes;

namespace Aiflow.Plugins.Shared.Acp;

internal sealed record AcpUsage(
    long InputTokens,
    long OutputTokens,
    long CachedReadTokens,
    long CachedWriteTokens,
    long ThoughtTokens,
    long TotalTokens);

internal sealed record NormalizedUsage(
    long Input,
    long Output,
    long Reasoning,
    long CacheRead,
    long CacheWrite);

internal static class AcpUsageHelper
{
    public static AcpUsage? Parse(JsonNode? raw)
    {
        if (raw is not JsonObject o)
        {
            return null;
        }

        var hasAny = IsNumber(o["inputTokens"])
            || IsNumber(o["outputTokens"])
            || IsNumber(o["cachedReadTokens"])
            || IsNumber(o["cachedWriteTokens"])
            || IsNumber(o["thoughtTokens"])
            || IsNumber(o["totalTokens"]);
        if (!hasAny)
        {
            return null;
        }

        return new AcpUsage(
            NumLong(o["inputTokens"]),
            NumLong(o["outputTokens"]),
            NumLong(o["cachedReadTokens"]),
            NumLong(o["cachedWriteTokens"]),
            NumLong(o["thoughtTokens"]),
            NumLong(o["totalTokens"]));
    }

    public static NormalizedUsage Normalize(AcpUsage u)
    {
        var rawInput = Math.Max(0, u.InputTokens);
        var rawOutput = Math.Max(0, u.OutputTokens);
        var cacheRead = Math.Max(0, u.CachedReadTokens);
        var cacheWrite = Math.Max(0, u.CachedWriteTokens);
        var thought = Math.Max(0, u.ThoughtTokens);
        var total = Math.Max(0, u.TotalTokens);

        var sumFresh = rawInput + cacheRead + cacheWrite;
        var sumInclRead = rawInput >= cacheRead ? rawInput + cacheWrite : -1;
        var sumInclBoth = rawInput >= cacheRead + cacheWrite ? rawInput : -1;

        var outputExcludesThought = thought > rawOutput;
        if (!outputExcludesThought && thought > 0 && total > 0)
        {
            bool Matches(long outVal) =>
                sumFresh + outVal == total
                || (sumInclRead >= 0 && sumInclRead + outVal == total)
                || (sumInclBoth >= 0 && sumInclBoth + outVal == total);

            outputExcludesThought = Matches(rawOutput + thought) && !Matches(rawOutput);
        }

        var output = outputExcludesThought ? rawOutput : Math.Max(0, rawOutput - thought);
        var effectiveOutput = outputExcludesThought ? rawOutput + thought : rawOutput;

        var input = rawInput + cacheRead;
        if (total > 0 && sumFresh + effectiveOutput > total)
        {
            if (cacheWrite > 0 && sumInclBoth >= 0 && sumInclBoth + effectiveOutput == total)
            {
                input = rawInput - cacheWrite;
            }
            else if (sumInclRead >= 0 && (sumInclRead + effectiveOutput == total || rawInput + effectiveOutput == total))
            {
                input = rawInput;
            }
        }

        return new NormalizedUsage(input, output, thought, cacheRead, cacheWrite);
    }

    private static bool IsNumber(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number;

    private static long NumLong(JsonNode? node)
    {
        if (node is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number)
        {
            if (v.TryGetValue(out long l))
            {
                return l;
            }

            if (v.TryGetValue(out double d) && double.IsFinite(d))
            {
                return (long)d;
            }
        }

        return 0;
    }
}

internal static class AcpDiff
{
    private const long MaxCells = 4_000_000;
    private const int Context = 3;

    public static JsonObject LineDiff(string path, string? oldText, string newText)
    {
        var a = SplitLines(oldText);
        var b = SplitLines(newText);

        var start = 0;
        while (start < a.Length && start < b.Length && a[start] == b[start])
        {
            start++;
        }

        var end = 0;
        while (end < a.Length - start
            && end < b.Length - start
            && a[a.Length - 1 - end] == b[b.Length - 1 - end])
        {
            end++;
        }

        var rows = RowsOf(a.AsSpan(start, a.Length - start - end), b.AsSpan(start, b.Length - start - end));
        var added = 0;
        var removed = 0;
        foreach (var row in rows)
        {
            if (row.Length > 0 && row[0] == '+')
            {
                added++;
            }
            else if (row.Length > 0 && row[0] == '-')
            {
                removed++;
            }
        }

        var result = new JsonObject
        {
            ["path"] = path,
            ["added"] = added,
            ["removed"] = removed,
        };
        if (added == 0 && removed == 0)
        {
            return result;
        }

        var from = Math.Max(0, start - Context);
        var beforeCount = start - from;
        var afterStart = a.Length - end;
        var afterCount = Math.Min(Context, a.Length - afterStart);
        var kept = rows.Count - added - removed + beforeCount + afterCount;

        static string Span(int fromLine, int count) => $"{(count > 0 ? fromLine + 1 : fromLine)},{count}";
        var head = $"@@ -{Span(from, kept + removed)} +{Span(from, kept + added)} @@";

        var lines = new List<string>(1 + beforeCount + rows.Count + afterCount) { head };
        for (var i = from; i < start; i++)
        {
            lines.Add(" " + a[i]);
        }

        lines.AddRange(rows);
        for (var i = afterStart; i < afterStart + afterCount; i++)
        {
            lines.Add(" " + a[i]);
        }

        result["patch"] = string.Join('\n', lines);
        return result;
    }

    private static List<string> RowsOf(ReadOnlySpan<string> a, ReadOnlySpan<string> b)
    {
        if ((long)a.Length * b.Length > MaxCells)
        {
            var fallback = new List<string>(a.Length + b.Length);
            for (var x = 0; x < a.Length; x++)
            {
                fallback.Add("-" + a[x]);
            }

            for (var y = 0; y < b.Length; y++)
            {
                fallback.Add("+" + b[y]);
            }

            return fallback;
        }

        var width = b.Length + 1;
        var table = new uint[(a.Length + 1) * width];
        for (var x = a.Length - 1; x >= 0; x--)
        {
            for (var y = b.Length - 1; y >= 0; y--)
            {
                table[(x * width) + y] = a[x] == b[y]
                    ? table[((x + 1) * width) + y + 1] + 1
                    : Math.Max(table[((x + 1) * width) + y], table[(x * width) + y + 1]);
            }
        }

        var rows = new List<string>(a.Length + b.Length);
        var i = 0;
        var j = 0;
        while (i < a.Length || j < b.Length)
        {
            if (i < a.Length && j < b.Length && a[i] == b[j])
            {
                rows.Add(" " + a[i]);
                i++;
                j++;
            }
            else if (i < a.Length && (j >= b.Length || table[((i + 1) * width) + j] >= table[(i * width) + j + 1]))
            {
                rows.Add("-" + a[i++]);
            }
            else
            {
                rows.Add("+" + b[j++]);
            }
        }

        return rows;
    }

    private static string[] SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (normalized.EndsWith('\n'))
        {
            normalized = normalized[..^1];
        }

        return normalized.Length == 0 ? [] : normalized.Split('\n');
    }
}
