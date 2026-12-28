using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Core;
using Aiflow.Plugin.Events;
using Aiflow.PluginHost;
using Microsoft.Data.Sqlite;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>
/// The events of the queue for the plugins, <c>&lt;home&gt;/app-plugins/events.db</c>. A scan compares the numbered transitions
/// of the tasks (<see cref="TaskHistory"/>) with the last number it saw, so a transition gives its events once, whenever the
/// scan runs. A task is its project, its id and its <c>created_at</c>: an id can be used again.
/// <para>What is lost has a number too (<c>missed</c>): a plugin that has confirmed less gets <see cref="EventBatch.Missed"/>.
/// A damaged file is moved aside and a new one starts from the tasks as they are.</para>
/// </summary>
public sealed partial class EventJournal : IDisposable
{
    public const string FileName = "events.db";

    /// <summary>How long an event waits for the plugins.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromDays(30);

    private const int SchemaVersion = 1;
    private const int Corrupt = 11; // SQLITE_CORRUPT
    private const int NotADatabase = 26; // SQLITE_NOTADB

    private readonly string _path;
    private readonly Func<IReadOnlyList<PluginProject>> _projects;
    private readonly TimeProvider _clock;
    private readonly Action<string> _log;
    private readonly Lock _gate = new();
    private SqliteConnection _db;
    private List<string> _readers = [];
    private TaskCompletionSource _changed = New();

    /// <summary>Opens the journal in <paramref name="folder"/>; a new one starts from the tasks of this moment.</summary>
    /// <exception cref="SqliteException">The file cannot be opened.</exception>
    public EventJournal(string folder, Func<IReadOnlyList<PluginProject>> projects, TimeProvider clock, Action<string> log)
    {
        (_path, _projects, _clock, _log) = (Path.Combine(folder, FileName), projects, clock, log);
        Directory.CreateDirectory(folder);
        try
        {
            _db = Open();
        }
        catch (SqliteException e) when (IsDamage(e))
        {
            _db = Again(e);
        }
    }

    private sealed record Seen(string Task, string CreatedAt);

    /// <summary>Deletes the journal of <paramref name="folder"/>: no plugin reads events any more.</summary>
    public static void Delete(string folder)
    {
        foreach (var tail in new[] { string.Empty, "-wal", "-shm" })
        {
            File.Delete(Path.Combine(folder, FileName + tail));
        }
    }

    /// <summary>
    /// The plugins that read events; a reader that is not among them is forgotten. <paramref name="fresh"/> has the right only
    /// now and gets what comes later. Any other new one was a reader before the file was lost, so it has missed events.
    /// </summary>
    public void SetReaders(IReadOnlyList<string> plugins, string? fresh = null) => Do(() =>
    {
        _readers = [.. plugins];
        var known = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = Command("SELECT plugin FROM reader;"))
        using (var rows = cmd.ExecuteReader())
        {
            while (rows.Read())
            {
                known.Add(rows.GetString(0));
            }
        }

        foreach (var gone in known.Where(k => k == fresh || !plugins.Contains(k)))
        {
            Run("DELETE FROM reader WHERE plugin = $p;", ("$p", gone));
        }

        foreach (var plugin in plugins.Where(p => p == fresh || !known.Contains(p)))
        {
            if (plugin == fresh)
            {
                ScanEach(); // what happened before the install is not for this plugin
            }
            else
            {
                Miss();
            }

            Run("INSERT INTO reader (plugin, confirmed) VALUES ($p, $n);", ("$p", plugin), ("$n", plugin == fresh ? Last() : 0));
        }

        return true;
    });

    /// <summary>Takes the new transitions of the projects into the journal.</summary>
    public void Scan() => Do(() =>
    {
        ScanEach();
        return true;
    });

    /// <summary>Takes the new transitions of one project into the journal.</summary>
    public void Scan(PluginProject project) => Do(() =>
    {
        ScanProject(project);
        return true;
    });

    /// <summary>
    /// The events after the last confirmed one. Without events and without a loss it waits for them, not longer than
    /// <paramref name="wait"/>, and holds no thread.
    /// </summary>
    public async Task<EventBatch> ReadAsync(string plugin, int max, TimeSpan wait, CancellationToken cancellation)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        end.CancelAfter(wait);
        while (true)
        {
            var (batch, changed) = Do(() => (Read(plugin, max), _changed.Task));
            if (batch.Events.Count > 0 || batch.Missed)
            {
                return batch;
            }

            try
            {
                await changed.WaitAsync(end.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancellation.ThrowIfCancellationRequested();
                return batch;
            }
        }
    }

    /// <summary>The plugin has handled everything up to <paramref name="last"/>. A smaller number than before changes nothing.</summary>
    /// <exception cref="PluginCallException">There is no such number yet.</exception>
    public void Confirm(string plugin, long last) => Do(() =>
    {
        if (last > Last())
        {
            throw new PluginCallException(PluginCallException.Failed, L($"события {last} ещё нет", $"there is no event {last} yet"));
        }

        Run("UPDATE reader SET confirmed = $n WHERE plugin = $p AND confirmed < $n;", ("$p", plugin), ("$n", last));
        return true;
    });

    public void Dispose()
    {
        lock (_gate)
        {
            _db.Dispose();
        }
    }

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static bool IsDamage(SqliteException e) => e.SqliteErrorCode is Corrupt or NotADatabase;

    private T Do<T>(Func<T> work)
    {
        lock (_gate)
        {
            try
            {
                return work();
            }
            catch (SqliteException e) when (IsDamage(e))
            {
                _db = Again(e);
                foreach (var plugin in _readers)
                {
                    Run("INSERT INTO reader (plugin, confirmed) VALUES ($p, 0);", ("$p", plugin));
                }

                return work();
            }
        }
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString());
        try
        {
            db.Open();
            _db = db;
            var version = Number("PRAGMA user_version;");
            if (version > SchemaVersion)
            {
                throw new AiflowError(L($"{FileName} создан более новой версией aiflow", $"{FileName} was created by a newer aiflow"));
            }

            Run("PRAGMA journal_mode=WAL;");
            if (version < SchemaVersion)
            {
                Create();
            }
            else if (Scalar("PRAGMA quick_check;") is not "ok" and var check)
            {
                throw new SqliteException($"quick_check: {check}", Corrupt);
            }

            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private void Create()
    {
        using var tx = _db.BeginTransaction();
        Run("""
            CREATE TABLE event (
                n INTEGER PRIMARY KEY AUTOINCREMENT,
                noted_at INTEGER NOT NULL,
                project TEXT NOT NULL,
                task TEXT NOT NULL,
                created_at TEXT NOT NULL,
                seq INTEGER NOT NULL,
                type TEXT NOT NULL,
                body TEXT NOT NULL,
                UNIQUE (project, task, created_at, seq, type)
            );
            CREATE INDEX event_noted ON event (noted_at);
            CREATE TABLE seen (
                project TEXT NOT NULL,
                task TEXT NOT NULL,
                created_at TEXT NOT NULL,
                seq INTEGER NOT NULL,
                PRIMARY KEY (project, task, created_at)
            );
            CREATE TABLE reader (plugin TEXT PRIMARY KEY, confirmed INTEGER NOT NULL);
            CREATE TABLE meta (key TEXT PRIMARY KEY, value INTEGER NOT NULL);
            """);
        // the numbers begin with the time: those of a new file are larger than all that a plugin got from the lost one
        Run("INSERT INTO sqlite_sequence (name, seq) VALUES ('event', $n);", ("$n", _clock.GetUtcNow().ToUnixTimeMilliseconds()));
        // whole seconds, as the times of the transitions
        Run("INSERT INTO meta (key, value) VALUES ('started_at', $t), ('missed', 0);", ("$t", _clock.GetUtcNow().ToUnixTimeSeconds()));
        foreach (var project in _projects())
        {
            foreach (var task in new Store(project.Root, _clock).Tasks())
            {
                if (TaskHistory.Transitions(task).Select(t => t.Seq).DefaultIfEmpty().Max() is > 0 and var last)
                {
                    Saw(project, Key(task), last);
                }
            }
        }

        Run($"PRAGMA user_version={SchemaVersion};");
        tx.Commit();
    }

    private SqliteConnection Again(SqliteException damage)
    {
        _log($"{FileName}: unreadable ({damage.Message}), moved to {FileName}.bad and created again");
        _db?.Dispose();
        File.Delete(_path + "-wal");
        File.Delete(_path + "-shm");
        File.Move(_path, _path + ".bad", overwrite: true);
        _db = Open();
        Miss();
        return _db;
    }

    // -- under _gate

    private void ScanEach()
    {
        foreach (var project in _projects())
        {
            ScanProject(project);
        }
    }

    private void ScanProject(PluginProject project)
    {
        var store = new Store(project.Root, _clock);
        var seen = new Dictionary<Seen, long>();
        using (var cmd = Command("SELECT task, created_at, seq FROM seen WHERE project = $p;", ("$p", project.Id)))
        using (var rows = cmd.ExecuteReader())
        {
            while (rows.Read())
            {
                seen[new Seen(rows.GetString(0), rows.GetString(1))] = rows.GetInt64(2);
            }
        }

        // a transition before both is not an event: the project was not in aiflow, or nobody read events yet
        var from = Number("SELECT value FROM meta WHERE key = 'started_at';");
        from = Math.Max(from, project.AddedAt?.ToUnixTimeSeconds() ?? 0);
        var cfg = new Lazy<JsonObject>(store.Config);
        var found = new List<(DateTimeOffset At, string Task, string CreatedAt, long Seq, QueueEvent Event)>();
        var last = new Dictionary<Seen, long>();
        var gap = false;
        foreach (var task in store.Tasks().SelectMany(t => seen.ContainsKey(Key(t)) ? [t] : Archived(store, t).Append(t)))
        {
            var key = Key(task);
            var before = seen.GetValueOrDefault(key);
            var at = DateTimeOffset.MinValue;
            foreach (var (seq, entry) in TaskHistory.Transitions(task).Where(t => t.Seq > before).OrderBy(t => t.Seq))
            {
                var time = Time.ParseIso(JsonRead.AsString(entry["at"])) ?? at;
                at = time > at ? time : at; // the order of the transitions counts, also when the clock went back
                var isNew = time.ToUnixTimeSeconds() >= from;
                gap |= isNew && seq != before + 1;
                before = last[key] = seq;
                if (isNew)
                {
                    found.AddRange(EventsOf(project, task, cfg, entry).Select(e => (at, key.Task, key.CreatedAt, seq, e)));
                }
            }
        }

        var now = _clock.GetUtcNow();
        var old = Number("SELECT COALESCE(MAX(n), 0) FROM event WHERE noted_at < $t;", ("$t", (now - Keep).ToUnixTimeSeconds()));
        if (last.Count == 0 && old == 0)
        {
            return;
        }

        using var tx = _db.BeginTransaction();
        if (old > 0)
        {
            Run("DELETE FROM event WHERE n <= $n;", ("$n", old));
            Run("UPDATE meta SET value = $n WHERE key = 'missed' AND value < $n;", ("$n", old));
        }

        if (gap)
        {
            Miss();
        }

        foreach (var (_, task, createdAt, seq, e) in found.OrderBy(f => f.At))
        {
            Run("""
                INSERT OR IGNORE INTO event (noted_at, project, task, created_at, seq, type, body)
                VALUES ($at, $p, $t, $c, $s, $type, $body);
                """, ("$at", now.ToUnixTimeSeconds()), ("$p", project.Id), ("$t", task), ("$c", createdAt), ("$s", seq), ("$type", e.Type),
                ("$body", PluginJson.Of(e).ToJsonString()));
        }

        foreach (var (key, seq) in last)
        {
            Saw(project, key, seq);
        }

        tx.Commit();
        if (found.Count > 0 || gap)
        {
            var waiting = _changed;
            _changed = New();
            waiting.SetResult();
        }
    }

    // The earlier tasks with the id of a task that is new here: their last transitions can be unseen.
    private static IEnumerable<JsonObject> Archived(Store store, JsonObject task)
    {
        var id = JsonRead.Str(task[TaskKeys.Id]);
        var archive = Path.Combine(store.Runs, ".archive");
        return !Directory.Exists(archive) || !TaskStates.IsTaskFolder(id)
            ? []
            : Directory.GetDirectories(archive, id + "-*").Order(StringComparer.Ordinal)
                .Where(d => ArchiveTail().IsMatch(Path.GetFileName(d)[id.Length..]))
                .Select(d => AiflowJson.Read(Path.Combine(d, "task.json"))).OfType<JsonObject>();
    }

    private static IEnumerable<QueueEvent> EventsOf(PluginProject project, JsonObject task, Lazy<JsonObject> cfg, JsonObject entry)
    {
        var to = JsonRead.AsString(entry["to"]);
        var e = new QueueEvent
        {
            At = Time.ParseIso(JsonRead.AsString(entry["at"])),
            Project = project.Id,
            Task = JsonRead.Str(task[TaskKeys.Id]),
            Kind = PluginTasks.KindOf(task),
            QueuedBy = task[TaskKeys.QueuedBy] is JsonObject by
                ? new EventOrigin { Plugin = JsonRead.AsString(by["plugin"]) ?? string.Empty, Key = JsonRead.AsString(by["key"]) ?? string.Empty }
                : null,
            PullRequest = JsonRead.Int(task[TaskKeys.Pr]),
            From = to is null ? null : PluginStates.Of(JsonRead.AsString(entry["from"])),
            To = PluginStates.Of(to),
        };
        if (to is null)
        {
            yield return e with { Type = EventType.Queued }; // the creation has no states
            yield break;
        }

        if (e.From != e.To)
        {
            yield return e with { Type = EventType.StateChanged };
        }

        if (to == "needs_human")
        {
            yield return e with { Type = EventType.NeedsUser, Reason = NeedsUserReason.Stopped };
        }
        else if (to == "plan_review" && !TaskStates.AutoApproves(task, cfg.Value) && !TaskStates.IsDirect(task))
        {
            yield return e with { Type = EventType.NeedsUser, Reason = NeedsUserReason.Plan };
        }
        else if (TaskStates.Terminal.Contains(to))
        {
            yield return e with { Type = EventType.Finished };
        }
    }

    private EventBatch Read(string plugin, int max)
    {
        if (Scalar("SELECT confirmed FROM reader WHERE plugin = $p;", ("$p", plugin)) is not long confirmed)
        {
            throw new PluginCallException(PluginCallException.Failed, L("журнал событий недоступен", "the events are not available"));
        }

        var events = new List<QueueEvent>();
        using (var cmd = Command("SELECT n, body FROM event WHERE n > $n ORDER BY n LIMIT $max;", ("$n", confirmed), ("$max", max)))
        using (var rows = cmd.ExecuteReader())
        {
            while (rows.Read())
            {
                events.Add(PluginJson.To<QueueEvent>(JsonNode.Parse(rows.GetString(1))) with { Number = rows.GetInt64(0) });
            }
        }

        var last = events.Count == max ? events[^1].Number : Last();
        var missed = Number("SELECT value FROM meta WHERE key = 'missed';");
        return new EventBatch { Events = events, Last = last, Missed = confirmed < missed && missed <= last };
    }

    // takes a number of its own: the plugins that have not confirmed it have missed something
    private void Miss() => Run("""
        UPDATE sqlite_sequence SET seq = seq + 1 WHERE name = 'event';
        UPDATE meta SET value = (SELECT seq FROM sqlite_sequence WHERE name = 'event') WHERE key = 'missed';
        """);

    private long Last() => Number("SELECT seq FROM sqlite_sequence WHERE name = 'event';");

    private void Saw(PluginProject project, Seen task, long seq) => Run("""
        INSERT INTO seen (project, task, created_at, seq) VALUES ($p, $t, $c, $s)
        ON CONFLICT (project, task, created_at) DO UPDATE SET seq = excluded.seq;
        """, ("$p", project.Id), ("$t", task.Task), ("$c", task.CreatedAt), ("$s", seq));

    private static Seen Key(JsonObject task) => new(JsonRead.Str(task[TaskKeys.Id]), JsonRead.AsString(task[TaskKeys.CreatedAt]) ?? string.Empty);

    private SqliteCommand Command(string sql, params ReadOnlySpan<(string Name, object Value)> parameters)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return cmd;
    }

    private void Run(string sql, params ReadOnlySpan<(string Name, object Value)> parameters)
    {
        using var cmd = Command(sql, parameters);
        cmd.ExecuteNonQuery();
    }

    private object? Scalar(string sql, params ReadOnlySpan<(string Name, object Value)> parameters)
    {
        using var cmd = Command(sql, parameters);
        return cmd.ExecuteScalar();
    }

    private long Number(string sql, params ReadOnlySpan<(string Name, object Value)> parameters) =>
        Convert.ToInt64(Scalar(sql, parameters), CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^-\d{8}-\d{6}\z")]
    private static partial Regex ArchiveTail();
}
