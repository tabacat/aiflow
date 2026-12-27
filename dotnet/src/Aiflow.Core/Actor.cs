using System.Text.Json.Nodes;

namespace Aiflow.Core;

/// <summary>
/// A plugin that decides in place of the user. A command of the queue and a flag of a task carry it in <c>by</c> and
/// <c>by_name</c>; what it did is in the history of the task and in the journal under its name. No actor: the user did it.
/// </summary>
public sealed record Actor
{
    private const string Prefix = "plugin:";
    private const int MaxName = 100;

    public Actor(string id, string name)
    {
        // the name goes into a line of the journal and into the texts of the sessions
        var line = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Id = id;
        Name = line.Length switch
        {
            0 => id,
            > MaxName => line[..MaxName],
            _ => line,
        };
    }

    public string Id { get; }

    public string Name { get; }

    /// <summary>The value of <c>by</c>.</summary>
    public string By => Prefix + Id;

    /// <summary>The plugin of a command or a flag; null: the user.</summary>
    public static Actor? Of(JsonObject? node) =>
        JsonRead.AsString(node?["by"]) is { } by && by.StartsWith(Prefix, StringComparison.Ordinal) && by.Length > Prefix.Length
            ? new Actor(by[Prefix.Length..], JsonRead.AsString(node!["by_name"]) ?? string.Empty)
            : null;

    /// <summary>Puts the plugin into a command or a flag.</summary>
    public JsonObject Sign(JsonObject node)
    {
        node["by"] = By;
        node["by_name"] = Name;
        return node;
    }

    /// <summary>
    /// Saves the task with an entry of its history about what the plugin did (no transition: it has no number), then writes the
    /// same into the journal. The texts go after the name of the plugin.
    /// </summary>
    public void Record(Store store, JsonObject t, string ru, string en, TimeProvider? clock = null)
    {
        if (t[TaskKeys.History] is not JsonArray history)
        {
            t[TaskKeys.History] = history = [];
        }

        history.Add(new JsonObject
        {
            ["at"] = Time.Iso(clock),
            ["from"] = t[TaskKeys.State]?.DeepClone(),
            ["to"] = t[TaskKeys.State]?.DeepClone(),
            ["note"] = Says(ru, en),
            ["by"] = By,
        });
        store.SaveTask(t);
        var id = JsonRead.Str(t[TaskKeys.Id]);
        store.Event("config", id, $"{id}: {Says(ru, en)}", this);
    }

    /// <summary>The queue refused what the plugin had asked for: a line of the journal, the user is not called.</summary>
    public void Refused(Store store, string task, string ru, string en, string why) =>
        store.Event("config", task, $"{task}: {Says(ru, en)}: {why}", this);

    /// <summary>A line about the plugin: its name, then the text.</summary>
    public string Says(string ru, string en) => Lang.L($"плагин «{Name}» {ru}", $"the plugin {Name} {en}");
}
