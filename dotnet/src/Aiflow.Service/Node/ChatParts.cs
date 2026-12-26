using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Chats;
using Aiflow.Service.Actions;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Node;

/// <summary>
/// The events of a session as they leave the machine: cleaned as the snapshot is, a long output of a tool cut, and
/// in parts of about 1 MB, so that no message comes near the limit of the server.
/// </summary>
/// <param name="roots">The folders of the projects of this machine.</param>
internal sealed class ChatParts(IEnumerable<string> roots)
{
    /// <summary>The longest output of a tool, in bytes.</summary>
    public const int MaxOutput = 256 * 1024;

    /// <summary>A part ends when it has this many bytes.</summary>
    public const int PartSize = 1024 * 1024;

    // an event above this has another long text than the output: each of its texts is cut, more and more
    private const int MaxEvent = 4 * 1024 * 1024;

    private readonly Func<JsonNode?, JsonNode?> _clean = RemoteState.Cleaner(roots);

    public JsonNode? Clean(JsonNode? value) => _clean(value);

    /// <summary>The events in parts, in their order; one empty last part when there are none.</summary>
    public IEnumerable<(JsonArray Events, bool Last)> Split(IReadOnlyList<JsonObject> events)
    {
        var part = new JsonArray();
        long size = 0;
        foreach (var one in events)
        {
            var ready = Ready(one);
            var bytes = JsonSocket.Bytes(ready).Length;
            if (part.Count > 0 && size + bytes > PartSize)
            {
                yield return (part, false);
                (part, size) = ([], 0);
            }

            part.Add(ready);
            size += bytes;
        }

        yield return (part, true);
    }

    // cleaned first: a cut can leave the half of a path, which no rule would find
    private JsonObject Ready(JsonObject source)
    {
        var e = (JsonObject)_clean(source)!;
        if (JsonRead.AsString(e["output"]) is { } output)
        {
            e["output"] = Cut(output, MaxOutput);
        }

        for (var max = MaxOutput; max > 0 && JsonSocket.Bytes(e).Length > MaxEvent; max /= 16)
        {
            e = (JsonObject)CutAll(e, max)!;
        }

        return e;
    }

    private static JsonNode? CutAll(JsonNode? value, int max) => value switch
    {
        JsonObject o => new JsonObject(o.Select(kv => KeyValuePair.Create(kv.Key, CutAll(kv.Value, max)))),
        JsonArray a => new JsonArray([.. a.Select(x => CutAll(x, max))]),
        JsonValue v when v.TryGetValue<string>(out var s) => Cut(s, max),
        _ => value?.DeepClone(),
    };

    private static string Cut(string text, int max)
    {
        if (Encoding.UTF8.GetByteCount(text) <= max)
        {
            return text;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        var end = max;
        while (end > 0 && (bytes[end] & 0xC0) == 0x80)
        {
            end--; // not in the middle of a character
        }

        return Encoding.UTF8.GetString(bytes, 0, end)
            + L("\n… (обрезано: целиком — в локальной панели)", "\n… (cut: the whole text is in the local panel)");
    }
}
