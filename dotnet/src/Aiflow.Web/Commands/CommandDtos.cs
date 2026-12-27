using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Server.Chats;
using Aiflow.Server.Data;
using Aiflow.Server.Modes;
using Aiflow.Server.Nodes;

namespace Aiflow.Server.Commands;

/// <summary>Shapes of commands in the database (<c>Payload</c>, <c>Result</c>) and in the answers.</summary>
public static class CommandDtos
{
    /// <summary>Fields of a command that have no own column: <c>Command.Payload</c>.</summary>
    public sealed record Payload(string? Task, JsonElement? Value, bool Later);

    /// <summary>The result of a node: <c>Command.Result</c>.</summary>
    public sealed record Result(bool Ok, JsonElement? Data, string? Error);

    /// <summary>A command as the node receives it from <c>POST /node/v2/commands/poll</c>.</summary>
    public sealed record NodeCommand(
        Guid Id, string Project, string Action, string? Task, JsonElement? Value, bool Later,
        string CreatedAt, string ExpiresAt, string IssuedBy);

    /// <summary>A command as the user sees it in <c>GET /api/commands/{id}</c>.</summary>
    public sealed record UserCommand(
        Guid Id, string Status, string Project, string Action, string? Task, string CreatedAt, string ExpiresAt,
        string? DeliveredAt, string IssuedBy, JsonNode? Result);

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, NodeProtocol.Json);

    public static Payload ReadPayload(Command command) =>
        (command.Payload is null ? null : JsonSerializer.Deserialize<Payload>(command.Payload, NodeProtocol.Json))
        ?? new Payload(null, null, false);

    /// <summary>The payload that a final command keeps: the value of a chat action is the text of a chat and goes.</summary>
    public static string? FinalPayload(Command command) =>
        CommandStore.IsChat(command.Action) ? Serialize(ReadPayload(command) with { Value = null }) : command.Payload;

    /// <summary>The ids of the files of a message; none for any other command and for a final one.</summary>
    public static IReadOnlyList<string> FileIds(Command command) =>
        command.Action == ActionRegistry.SessionSend && TryFileIds(ReadPayload(command).Value, out var ids) ? ids : [];

    /// <summary>
    /// The ids in <c>files</c> of the value of <c>session_send</c>: at most <see cref="ChatLimits.MaxFiles"/> objects
    /// <c>{id, name}</c> with nothing else in them. False for another form; no <c>files</c> is an empty list.
    /// </summary>
    public static bool TryFileIds(JsonElement? value, out IReadOnlyList<string> ids)
    {
        ids = [];
        if (value is not { ValueKind: JsonValueKind.Object } v || !v.TryGetProperty("files", out var files)
            || files.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > ChatLimits.MaxFiles || !files.EnumerateArray().All(IsFile))
        {
            return false;
        }

        ids = [.. files.EnumerateArray().Select(f => f.GetProperty("id").GetString()!)];
        return true;
    }

    private static bool IsFile(JsonElement file) =>
        file.ValueKind == JsonValueKind.Object
        && file.EnumerateObject().Count() == 2
        && file.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && NodeDtos.IsId43(id.GetString())
        && file.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
        && name.GetString() is { Length: > 0 and <= ChatLimits.MaxFileName };

    public static Result? ReadResult(Command command) =>
        command.Result is null ? null : JsonSerializer.Deserialize<Result>(command.Result, NodeProtocol.Json);

    public static NodeCommand ForNode(Command command)
    {
        var payload = ReadPayload(command);
        return new NodeCommand(
            command.Id, command.Project, command.Action, payload.Task, payload.Value, payload.Later,
            Time(command.CreatedAt), Time(command.ExpiresAt), command.IssuedBy);
    }

    public static UserCommand ForUser(Command command)
    {
        var result = ReadResult(command);
        JsonNode? resultNode = null;
        if (result is not null)
        {
            resultNode = new JsonObject
            {
                ["ok"] = result.Ok,
                ["data"] = VisibleData(command, result.Data),
                ["error"] = result.Error,
            };
        }

        return new UserCommand(
            command.Id, command.Status, command.NodeId + "/" + command.Project, command.Action, ReadPayload(command).Task,
            Time(command.CreatedAt), Time(command.ExpiresAt), command.DeliveredAt is { } at ? Time(at) : null,
            command.IssuedBy, resultNode);
    }

    /// <summary>
    /// The data of a result as the user may see it: for <c>get_settings</c> the keys of
    /// <see cref="NodeCommands.HiddenSettings"/> are removed, whatever the node sent; the groups of a node get its prefix.
    /// </summary>
    public static JsonNode? VisibleData(Command command, JsonElement? data)
    {
        if (data is not { } element || element.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        var node = JsonSerializer.SerializeToNode(element);
        if (command.Action == ActionRegistry.Groups && node?["project_groups"] is JsonArray groups)
        {
            PrefixGroups(groups, command.NodeId);
        }

        if (command.Action == ActionRegistry.GetSettings && node is JsonObject settings)
        {
            foreach (var key in NodeCommands.HiddenSettings)
            {
                settings.Remove(key);
            }
        }

        return node;
    }

    /// <summary>The ids and the project keys of the groups of a node as the hub names them: <c>&lt;node_id&gt;/…</c>.</summary>
    public static void PrefixGroups(JsonArray groups, string nodeId)
    {
        JsonNode? Named(JsonNode? name) => name is JsonValue v && v.TryGetValue<string>(out var text) ? $"{nodeId}/{text}" : null;
        foreach (var group in groups.OfType<JsonObject>())
        {
            group["id"] = Named(group["id"]);
            group["keys"] = new JsonArray([.. (group["keys"] as JsonArray ?? []).Select(Named).Where(k => k is not null)]);
        }
    }

    /// <summary>A UTC time from the database in the protocol format.</summary>
    public static string Time(DateTime utc) =>
        NodeProtocol.FormatTime(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)));
}
