using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.Service.Mcp;

/// <summary>JSON-RPC over stdio for the MCP servers of aiflow: one message per line.</summary>
internal static class McpLines
{
    /// <summary>
    /// Passes each message of <paramref name="stdin"/> to <paramref name="handle"/> until the stream ends. A line that is not
    /// JSON (or not UTF-8) goes as a parse error to <paramref name="answer"/>; a value that is not an object and an empty line
    /// are passed over.
    /// </summary>
    public static void Read(Stream stdin, Action<JsonObject> handle, Action<JsonObject> answer)
    {
        var strict = new UTF8Encoding(false, true);
        using var input = new BufferedStream(stdin);
        var line = new List<byte>();
        while (true)
        {
            var next = input.ReadByte();
            if (next >= 0 && next != '\n')
            {
                line.Add((byte)next);
                continue;
            }

            JsonNode? message = null;
            try
            {
                message = Parse(line, strict);
            }
            catch (Exception e) when (e is JsonException or ArgumentException)
            {
                answer(Error(null, -32700, "parse error"));
            }

            if (message is JsonObject request)
            {
                handle(request);
            }

            line.Clear();
            if (next < 0)
            {
                return;
            }
        }
    }

    public static void Write(TextWriter stdout, JsonObject answer)
    {
        stdout.Write(AiflowJson.Line(answer) + "\n");
        stdout.Flush();
    }

    /// <summary>The version for the handshake: the wanted one when the server knows it, else the newest.</summary>
    public static string Protocol(JsonObject args) =>
        JsonRead.AsString(args["protocolVersion"]) is { } want && McpServer.Protocols.Contains(want) ? want : McpServer.Protocols[0];

    public static JsonObject Result(JsonNode id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };

    public static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    /// <summary>The answer of a tool as a text.</summary>
    public static JsonObject Text(string text, bool isError = false)
    {
        var result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };
        if (isError)
        {
            result["isError"] = true;
        }

        return result;
    }

    private static JsonNode? Parse(List<byte> raw, UTF8Encoding strict)
    {
        var start = 0;
        var end = raw.Count;
        while (start < end && IsSpace(raw[start]))
        {
            start++;
        }

        while (end > start && IsSpace(raw[end - 1]))
        {
            end--;
        }

        return start == end ? null : AiflowJson.Parse(strict.GetString([.. raw.Skip(start).Take(end - start)]));
    }

    private static bool IsSpace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0b or 0x0c;
}
