using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Core;

namespace Aiflow.Service.Actions;

/// <summary>
/// The cleaned snapshot of the projects for the server: what leaves the machine has no paths, no tokens and no commands
/// of the project.
/// </summary>
public static partial class RemoteState
{
    /// <summary>Keys removed at any depth.</summary>
    public static readonly IReadOnlySet<string> DropKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "root", "env", "test_command", "worktree_setup", "after_merge", "step_scripts", "scripts_pending", "panel_token",
        "token", "open_url",
    };

    /// <summary>
    /// A <c>config</c> event whose text carries the test command or the worktree setup; only its name stays.
    /// </summary>
    [GeneratedRegex(@"^(команда тестов|test command|подготовка рабочей копии|worktree setup)\s*:", RegexOptions.IgnoreCase)]
    public static partial Regex SecretConfigRegex();

    /// <summary>
    /// <paramref name="value"/> without what does not leave the machine: the paths (the project root →
    /// <c>&lt;project&gt;</c>, the home folder → <c>~</c>), the keys of <see cref="DropKeys"/> at any depth and the values in
    /// the <c>config</c> events of the test command and the worktree setup. <paramref name="home"/>: the home folder
    /// (null: this user's).
    /// </summary>
    public static JsonNode? Sanitize(JsonNode? value, string? root = null, string? home = null) =>
        Sanitize(value, root is null ? [] : new[] { root }, home);

    /// <summary>
    /// The same for a value that can name several projects (the result of a command): each of <paramref name="roots"/> →
    /// <c>&lt;project&gt;</c>, the longest path first, so that a project inside the folder of another one is replaced whole.
    /// </summary>
    public static JsonNode? Sanitize(JsonNode? value, IEnumerable<string> roots, string? home = null) =>
        Cleaner(roots, home)(value);

    /// <summary><see cref="Sanitize(JsonNode?, IEnumerable{string}, string?)"/> for many values with the same roots.</summary>
    public static Func<JsonNode?, JsonNode?> Cleaner(IEnumerable<string> roots, string? home = null)
    {
        var rules = PathRules(roots, home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return value => Clean(value, rules);
    }

    /// <summary>
    /// The projects the server sees, cleaned: all but the initialized ones with <c>"remote": false</c> in
    /// <c>.aiflow/config.json</c>. <c>chats</c>: the server can ask for the chats of the project (<c>remote_chats</c>);
    /// <c>chat_files</c>: a message there can have files.
    /// </summary>
    public static JsonArray RemoteProjects(IEnumerable<KeyValuePair<string, Store>> stores, Func<string, Store, JsonObject> projectState,
        string? home = null)
    {
        var output = new JsonArray();
        var chats = GlobalSettings.Read().RemoteChats;
        foreach (var (key, store) in stores)
        {
            if (!Open(store))
            {
                continue;
            }

            var state = (JsonObject)Sanitize(projectState(key, store), store.Root, home)!;
            if (chats && store.Initialized)
            {
                state["chats"] = true;
                state["chat_files"] = true;
            }

            output.Add(state);
        }

        return output;
    }

    /// <summary>The project is closed to the server: <c>"remote": false</c> in its config.</summary>
    public static bool Hidden(Store store) => store.Config()["remote"] is JsonValue v && v.GetValueKind() == JsonValueKind.False;

    /// <summary>The server sees the project; one that is not set up has no config that could close it.</summary>
    public static bool Open(Store store) => !store.Initialized || !Hidden(store);

    /// <summary>
    /// The snapshot of the node for <c>PUT /node/v2/state</c>. <c>project_groups</c> has only the projects of the snapshot;
    /// <paramref name="limits"/>: the <c>limits</c> of the service, left out when there are none.
    /// </summary>
    public static JsonObject State(IEnumerable<KeyValuePair<string, Store>> stores, Func<string, Store, JsonObject> projectState,
        long seq, TimeProvider? clock = null, string? home = null, JsonNode? limits = null)
    {
        var all = stores.ToList();
        var projects = RemoteProjects(all, projectState, home);
        var keys = projects.Select(p => JsonRead.AsString(p!["key"])).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var state = new JsonObject
        {
            ["plugin_version"] = BuildInfo.Version,
            ["lang"] = Lang.Current,
            ["now"] = Zulu((clock ?? TimeProvider.System).GetUtcNow()),
            ["seq"] = seq,
            ["projects"] = projects,
            ["project_groups"] = ProjectGroups.ToJson(ProjectGroups.Visible(GlobalSettings.ReadGroups(), keys.Contains)),
        };
        if (limits is JsonObject)
        {
            state["limits"] = Sanitize(limits, all.Select(s => s.Value.Root), home);
        }

        return state;
    }

    /// <summary>The time as <c>YYYY-MM-DDTHH:MM:SSZ</c> in UTC.</summary>
    public static string Zulu(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>The replacements of the paths, the longest first; case-insensitive on Windows.</summary>
    private static List<(Regex Rx, string Replacement)> PathRules(IEnumerable<string> roots, string home)
    {
        var pairs = new List<(string Text, string Replacement)>();
        foreach (var root in roots)
        {
            pairs.AddRange(Spellings(root).Select(p => (p, "<project>")));
        }

        if (home.Length > 1)
        {
            pairs.AddRange(Spellings(home).Select(p => (p, "~")));
        }

        var options = OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<(Regex, string)>();
        foreach (var (text, replacement) in pairs.OrderByDescending(p => p.Text.Length))
        {
            if (text.Length > 0 && seen.Add(text))
            {
                output.Add((new Regex(Regex.Escape(text), options), replacement));
            }
        }

        return output;
    }

    // a path as programs write it; the output of a tool also has the ones of JSON text and of Git Bash
    private static IEnumerable<string> Spellings(string path)
    {
        var slashes = path.Replace('\\', '/');
        yield return path;
        yield return slashes;
        yield return path.Replace("\\", @"\\", StringComparison.Ordinal);
        if (slashes.Length > 2 && char.IsAsciiLetter(slashes[0]) && slashes[1] == ':' && slashes[2] == '/')
        {
            yield return $"/{char.ToLowerInvariant(slashes[0])}{slashes[2..]}";
        }
    }

    private static JsonNode? Clean(JsonNode? value, List<(Regex Rx, string Replacement)> rules, bool folder = false)
    {
        switch (value)
        {
            case JsonObject obj:
                var output = new JsonObject();
                foreach (var (key, item) in obj)
                {
                    // an attached folder leaves the machine without its path
                    if (DropKeys.Contains(key) || (folder && key == "path"))
                    {
                        continue;
                    }

                    output[key] = key == AttachedFolders.Key && item is JsonArray list
                        ? new JsonArray([.. list.Select(x => Clean(x, rules, folder: true))])
                        : Clean(item, rules);
                }

                if (JsonRead.AsString(output["kind"]) == "config" && output["text"] is JsonValue tv && tv.TryGetValue<string>(out var text))
                {
                    var m = SecretConfigRegex().Match(text);
                    if (m.Success)
                    {
                        output["text"] = m.Groups[1].Value;
                    }
                }

                return output;
            case JsonArray arr:
                return new JsonArray([.. arr.Select(x => Clean(x, rules))]);
            case JsonValue v when v.TryGetValue<string>(out var s):
                foreach (var (rx, replacement) in rules)
                {
                    s = rx.Replace(s, replacement.Replace("$", "$$", StringComparison.Ordinal));
                }

                return s;
            default:
                return value?.DeepClone();
        }
    }
}
