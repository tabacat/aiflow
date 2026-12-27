using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aiflow.Server.Commands;

namespace Aiflow.Server.State;

/// <summary>
/// A valid snapshot of a node: its <c>seq</c>, the JSON as sent, the plugin version and the clock of the node, if any, and what
/// the notifications need of its projects.
/// </summary>
public sealed record ParsedSnapshot(
    long Seq, string Json, string? PluginVersion, DateTimeOffset? Now, IReadOnlyList<SnapshotProject> Projects);

/// <param name="Failed">The node could not read the project: it has no tasks and no events then.</param>
/// <param name="Events">The newest first.</param>
/// <param name="Waiting">The ids of the tasks that wait for the user.</param>
public sealed record SnapshotProject(
    string Key, string Name, bool Failed, IReadOnlyList<SnapshotEvent> Events, IReadOnlySet<string> Waiting)
{
    public IReadOnlyDictionary<string, SnapshotTask> Tasks { get; init; } = new Dictionary<string, SnapshotTask>();
}

/// <param name="Questions">The plan has open questions.</param>
/// <param name="PlanAt">The version of the plan that waits for an approval; null also from an older node.</param>
/// <param name="StopAt">The same for a stop that waits for a retry.</param>
public sealed record SnapshotTask(string? State, bool Questions, bool PlanApproved, string? PlanAt, string? StopAt);

/// <param name="Task">Null: the event is about the project.</param>
public sealed record SnapshotEvent(string At, string Kind, string? Task, string Text);

/// <summary>Reads the body of <c>PUT /node/v2/state</c>: optional gzip, 10 MB before and after decompression, validation.</summary>
public static partial class SnapshotReader
{
    public const int MaxBytes = 10 * 1024 * 1024;

    public const int MaxPluginVersionLength = 64;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    public static partial Regex ProjectKey();

    /// <summary>Reads an opened body. gzip is known by its first two bytes: JSON never starts with them.</summary>
    public static async Task<(ParsedSnapshot? Snapshot, BodyError? Error)> ReadAsync(byte[] body, CancellationToken ct)
    {
        var bytes = body;
        if (body is [0x1F, 0x8B, ..])
        {
            try
            {
                using var compressed = new MemoryStream(body);
                await using var unzip = new GZipStream(compressed, CompressionMode.Decompress);
                bytes = await BodyReader.ReadLimitedAsync(unzip, MaxBytes, ct);
            }
            catch (InvalidDataException)
            {
                return (null, BodyError.BadRequest("The body is not valid gzip."));
            }

            if (bytes is null)
            {
                return (null, BodyError.TooLarge(MaxBytes));
            }
        }

        var (root, error) = BodyReader.ParseObject(bytes);
        if (error is not null)
        {
            return (null, error);
        }

        if (!root.TryGetProperty("seq", out var seqElement)
            || seqElement.ValueKind != JsonValueKind.Number
            || !seqElement.TryGetInt64(out var seq)
            || seq < 0)
        {
            return (null, BodyError.BadRequest("seq must be an integer >= 0."));
        }

        if (!root.TryGetProperty("projects", out var projects) || projects.ValueKind != JsonValueKind.Array)
        {
            return (null, BodyError.BadRequest("projects must be an array."));
        }

        var read = new List<SnapshotProject>();
        foreach (var project in projects.EnumerateArray())
        {
            if (Text(project, "key") is not { } key || !ProjectKey().IsMatch(key))
            {
                return (null, BodyError.BadRequest("Each project must be an object with key matching ^[A-Za-z0-9_-]{1,64}$."));
            }

            read.Add(ReadProject(project, key));
        }

        string? pluginVersion = null;
        if (root.TryGetProperty("plugin_version", out var version)
            && version.ValueKind == JsonValueKind.String
            && version.GetString() is { Length: > 0 and <= MaxPluginVersionLength } text)
        {
            pluginVersion = text;
        }

        DateTimeOffset? now = DateTimeOffset.TryParse(Text(root, "now"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
        return (new ParsedSnapshot(seq, Encoding.UTF8.GetString(bytes), pluginVersion, now, read), null);
    }

    // The form of the rows follows the panel and is not fixed by the protocol: what is not as expected is left out.
    private static SnapshotProject ReadProject(JsonElement project, string key) => new(
        key,
        Text(project, "name") is { Length: > 0 } name ? name : key,
        IsSet(project, "error"),
        [.. Rows(project, "events")
            .Select(e => (At: Text(e, "at"), Kind: Text(e, "kind"), Row: e))
            .Where(e => e.At is not null && e.Kind is not null)
            .Select(e => new SnapshotEvent(e.At!, e.Kind!, Text(e.Row, "task") is { Length: > 0 } task ? task : null, Text(e.Row, "text") ?? string.Empty))],
        Rows(project, "tasks").Where(t => IsSet(t, "needs")).Select(t => Text(t, "id")).OfType<string>().ToHashSet(StringComparer.Ordinal))
    {
        Tasks = Rows(project, "tasks").Select(t => (Id: Text(t, "id"), Row: t)).Where(t => t.Id is not null)
            .DistinctBy(t => t.Id, StringComparer.Ordinal).ToDictionary(t => t.Id!, t => ReadTask(t.Row), StringComparer.Ordinal),
    };

    private static SnapshotTask ReadTask(JsonElement row) => new(
        Text(row, "state"),
        row.TryGetProperty("questions", out var questions) && questions.ValueKind == JsonValueKind.Array && questions.GetArrayLength() > 0,
        IsSet(row, "plan_approved"),
        Text(row, "plan_at") is { Length: > 0 } plan ? plan : null,
        Text(row, "stop_at") is { Length: > 0 } stop ? stop : null);

    private static IEnumerable<JsonElement> Rows(JsonElement project, string name) =>
        project.TryGetProperty(name, out var rows) && rows.ValueKind == JsonValueKind.Array
            ? rows.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object)
            : [];

    private static string? Text(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool IsSet(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value)
        && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.False)
        && !(value.ValueKind == JsonValueKind.String && value.GetString()!.Length == 0);

    /// <summary>The project keys of a stored snapshot, each with its <c>chats</c>.</summary>
    public static IReadOnlyDictionary<string, bool> Projects(string json)
    {
        using var document = JsonDocument.Parse(json);
        var keys = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (document.RootElement.TryGetProperty("projects", out var projects) && projects.ValueKind == JsonValueKind.Array)
        {
            foreach (var project in projects.EnumerateArray())
            {
                if (project.ValueKind == JsonValueKind.Object
                    && project.TryGetProperty("key", out var key)
                    && key.ValueKind == JsonValueKind.String)
                {
                    keys[key.GetString()!] = project.TryGetProperty("chats", out var chats) && chats.ValueKind == JsonValueKind.True;
                }
            }
        }

        return keys;
    }
}
