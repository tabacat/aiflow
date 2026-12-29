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
    public static JsonObject LineDiff(string path, string? oldText, string newText)
    {
        var oldLines = SplitLines(oldText);
        var newLines = SplitLines(newText);

        var prefix = 0;
        while (prefix < oldLines.Length && prefix < newLines.Length && oldLines[prefix] == newLines[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < oldLines.Length - prefix
            && suffix < newLines.Length - prefix
            && oldLines[oldLines.Length - 1 - suffix] == newLines[newLines.Length - 1 - suffix])
        {
            suffix++;
        }

        var removed = oldLines.Length - prefix - suffix;
        var added = newLines.Length - prefix - suffix;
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

        const int context = 3;
        var startOld = Math.Max(0, prefix - context);
        var endOld = Math.Min(oldLines.Length, oldLines.Length - suffix + context);
        var startNew = Math.Max(0, prefix - context);
        var endNew = Math.Min(newLines.Length, newLines.Length - suffix + context);

        var oldCount = endOld - startOld;
        var newCount = endNew - startNew;
        var oldHeaderStart = oldCount == 0 ? 0 : startOld + 1;
        var newHeaderStart = newCount == 0 ? 0 : startNew + 1;

        var lines = new List<string>
        {
            $"@@ -{oldHeaderStart},{oldCount} +{newHeaderStart},{newCount} @@",
        };
        for (var i = startOld; i < prefix; i++)
        {
            lines.Add(" " + oldLines[i]);
        }

        for (var i = prefix; i < oldLines.Length - suffix; i++)
        {
            lines.Add("-" + oldLines[i]);
        }

        for (var i = prefix; i < newLines.Length - suffix; i++)
        {
            lines.Add("+" + newLines[i]);
        }

        for (var i = oldLines.Length - suffix; i < endOld; i++)
        {
            lines.Add(" " + oldLines[i]);
        }

        result["patch"] = string.Join('\n', lines);
        return result;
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
