using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RecurringTasks;

/// <summary>
/// All records in memory and in <c>recurring.json</c>. A reader takes a snapshot and never waits; a change is written to the
/// file first, so a change that cannot be written did not happen.
/// </summary>
internal sealed class RecordStore
{
    public const int MaxRecords = 100;

    private const int Schema = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    private readonly Lock _changing = new();
    private readonly string _file;
    private volatile IReadOnlyList<TaskRecord> _all = [];

    /// <exception cref="InvalidDataException">The file is damaged or of a newer version; it stays as it is.</exception>
    public RecordStore(string folder)
    {
        _file = Path.Combine(folder, "recurring.json");
        if (File.Exists(_file))
        {
            _all = Read(File.ReadAllText(_file));
        }
    }

    public IReadOnlyList<TaskRecord> All => _all;

    public TaskRecord? Find(string id) => _all.FirstOrDefault(r => r.Id == id);

    /// <summary>False: there are <see cref="MaxRecords"/> already.</summary>
    public bool Add(TaskRecord record)
    {
        lock (_changing)
        {
            if (_all.Count >= MaxRecords)
            {
                return false;
            }

            Write([.. _all, record]);
            return true;
        }
    }

    /// <summary>Changes the record as it is now; null: it is gone.</summary>
    public TaskRecord? Update(string id, Func<TaskRecord, TaskRecord> change)
    {
        lock (_changing)
        {
            if (Find(id) is not { } old)
            {
                return null;
            }

            var changed = change(old);
            if (!ReferenceEquals(changed, old))
            {
                Write([.. _all.Select(r => r.Id == id ? changed : r)]);
            }

            return changed;
        }
    }

    /// <summary>False: there was none.</summary>
    public bool Remove(string id)
    {
        lock (_changing)
        {
            if (Find(id) is null)
            {
                return false;
            }

            Write([.. _all.Where(r => r.Id != id)]);
            return true;
        }
    }

    private void Write(IReadOnlyList<TaskRecord> records)
    {
        var next = _file + ".new";
        using (var stream = File.Create(next))
        {
            JsonSerializer.Serialize(stream, new Contents(Schema, records), Options);
            stream.Flush(flushToDisk: true);
        }

        File.Move(next, _file, overwrite: true);
        _all = records;
    }

    private IReadOnlyList<TaskRecord> Read(string text)
    {
        Contents? contents;
        try
        {
            // the schema first: a newer file can have fields that do not fit
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("schema", out var schema)
                && schema.ValueKind == JsonValueKind.Number && schema.GetDouble() > Schema)
            {
                throw new InvalidDataException(Words.L($"{_file} записан более новой версией плагина: обновите плагин",
                    $"{_file} is of a newer version of the plugin: update the plugin"));
            }

            contents = json.Deserialize<Contents>(Options);
        }
        catch (JsonException e)
        {
            throw Damaged(e.Message, e);
        }

        if (contents is not { Schema: Schema, Records: { } records })
        {
            throw Damaged("schema, records");
        }

        foreach (var record in records)
        {
            if (record is not { Id.Length: > 0, Name: not null, Project: not null, Text: not null, What: not null, Schedule: not null, Runs: not null }
                || record.Agent is { Plugin: null } or { Name: null } || record.Runs.Any(r => r is null) || record.Schedule.Problem(DateTimeOffset.UtcNow, TimeZoneInfo.Utc) is not (null or "never"))
            {
                throw Damaged($"id {record?.Id}");
            }
        }

        return records;
    }

    private InvalidDataException Damaged(string what, Exception? inner = null) =>
        new(Words.L($"{_file} повреждён ({what}): исправьте или уберите его", $"{_file} is damaged ({what}): repair it or take it away"), inner);

    private sealed record Contents(int Schema, IReadOnlyList<TaskRecord>? Records);
}
