using System.Globalization;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Tools.Sessions;

namespace Aiflow.Tools;

/// <summary>
/// How a session worked, as it is stored in a task and in <c>coordinator.json</c> (<see cref="TaskKeys.SessionActivity"/>):
/// <c>{ compactions: [ISO time], turns: [[ISO start, minutes]], log }</c>. The compactions of the context come from the
/// transcript of a Claude Code conversation, or from the event log of any other session, never from both. The turns come
/// from the event log, without the time in which the session waited for an answer. <c>log</c> is the stamp of the event
/// log: with the same one the log is not read again.
/// </summary>
public static class SessionActivity
{
    /// <summary>The codes of a compaction that is done; <c>compact_failed</c> is not one.</summary>
    private static readonly string[] CompactionCodes = ["context_compaction", "compacted"];

    /// <summary>
    /// The activity of a session, with what <paramref name="stored"/> already has: a log or a transcript can be deleted, its
    /// numbers stay. Null when nothing is known. <paramref name="conversation"/>: the id of the conversation, which names a
    /// Claude Code transcript. <paramref name="hosted"/>: the hosted ids of the session, which name its event logs.
    /// <paramref name="seen"/>: the times of the compactions counted in earlier sessions; a resumed session copies them
    /// with its history.
    /// </summary>
    public static JsonObject? Collect(string conversation, IEnumerable<string?> hosted, JsonObject? stored, ISet<string> seen,
        TimeProvider? clock = null)
    {
        var compactions = new SortedSet<string>(Strings(stored?["compactions"]), StringComparer.Ordinal);
        var turns = new SortedDictionary<string, double>(StringComparer.Ordinal);
        foreach (var turn in (stored?["turns"] as JsonArray ?? []).OfType<JsonArray>().Where(t => t.Count == 2))
        {
            turns[JsonRead.Str(turn[0])] = JsonRead.Float(turn[1]) ?? 0;
        }

        var claude = HostedSessions.ToolOf(conversation) is null;
        if (claude)
        {
            compactions.UnionWith(Transcripts.Compactions(conversation, clock));
        }

        var log = JsonRead.AsString(stored?["log"]);
        var sids = hosted.OfType<string>().Where(s => HostedSessions.ToolOf(s) is not null).Distinct(StringComparer.Ordinal).ToList();
        // the stamp from before the read: what is written after it is read the next time
        if (Stamp(sids) is { } stamp && stamp != log)
        {
            log = stamp;
            foreach (var sid in sids)
            {
                var (own, worked) = ReadLog(HostedSessions.Events(sid));
                if (!claude)
                {
                    compactions.UnionWith(own);
                }

                foreach (var (start, minutes) in worked)
                {
                    turns[start] = minutes;
                }
            }
        }

        compactions.RemoveWhere(at => !seen.Add(at));
        if (log is null && compactions.Count == 0 && turns.Count == 0)
        {
            return null;
        }

        return new JsonObject
        {
            ["compactions"] = new JsonArray([.. compactions.Select(at => (JsonNode?)at)]),
            ["turns"] = new JsonArray([.. turns.Select(t => (JsonNode?)new JsonArray(t.Key, t.Value))]),
            ["log"] = log,
        };
    }

    /// <summary>The times of the compactions of a stored record.</summary>
    public static IEnumerable<string> Compactions(JsonObject? activity) => Strings(activity?["compactions"]);

    /// <summary>The turns of a stored record: the start and the minutes of work.</summary>
    public static IEnumerable<(string Start, double Minutes)> Turns(JsonObject? activity) =>
        (activity?["turns"] as JsonArray ?? []).OfType<JsonArray>().Where(t => t.Count == 2)
            .Select(t => (JsonRead.Str(t[0]), JsonRead.Float(t[1]) ?? 0));

    /// <summary>
    /// The compactions and the turns of an event log. A turn without an end (a crash, or it still runs) lasts until its last
    /// line. The time between an ask and its answer is not work; an ask without an answer lasts until the end of the turn.
    /// </summary>
    internal static (List<string> Compactions, List<(string Start, double Minutes)> Turns) ReadLog(IEnumerable<JsonObject> events)
    {
        var compactions = new List<string>();
        var turns = new List<(string, double)>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        Turn? open = null;

        void Close()
        {
            if (open is not null)
            {
                turns.Add((open.Id, open.Minutes()));
                open = null;
            }
        }

        foreach (var e in events.Where(MixedEvents.Unified))
        {
            if (JsonRead.AsString(e["at"]) is not { } at || Time.ParseIso(at) is not { } time)
            {
                continue;
            }

            var kind = JsonRead.AsString(e["kind"]);
            if (kind == "turn_start")
            {
                Close();
                open = new Turn(at, time, JsonRead.Int(e["turn"]));
                continue;
            }

            if (kind == "system" && JsonRead.AsString(e["code"]) is { } code && CompactionCodes.Contains(code)
                && (JsonRead.AsString(e["id"]) is not { Length: > 0 } id || ids.Add(id)))
            {
                compactions.Add(at);
            }

            if (open is null || JsonRead.Int(e["turn"]) != open.Number)
            {
                continue;
            }

            open.Last = time;
            switch (kind)
            {
                case "ask":
                    open.Ask(JsonRead.Str(e["id"]), time);
                    break;
                case "answer":
                    open.Answer(JsonRead.Str(e["ask_id"]), time);
                    break;
                case "turn_end":
                    Close();
                    break;
            }
        }

        Close();
        return (compactions, turns);
    }

    // the length and the write time of the logs that are there; null without any
    private static string? Stamp(List<string> sids)
    {
        var parts = new List<string>();
        foreach (var sid in sids)
        {
            var info = new FileInfo(HostedSessions.EventLog(sid));
            if (info.Exists)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{info.Length}:{info.LastWriteTimeUtc.Ticks}"));
            }
        }

        return parts.Count > 0 ? string.Join(' ', parts) : null;
    }

    private static IEnumerable<string> Strings(JsonNode? list) => (list as JsonArray ?? []).Select(x => JsonRead.AsString(x)).OfType<string>();

    private sealed class Turn(string id, DateTimeOffset start, long? number)
    {
        private readonly DateTimeOffset _start = start;
        private readonly HashSet<string> _asks = new(StringComparer.Ordinal);
        private DateTimeOffset _waitsSince;
        private TimeSpan _waited;

        public string Id => id;

        public long? Number => number;

        public DateTimeOffset Last { get; set; } = start;

        public void Ask(string ask, DateTimeOffset at)
        {
            if (_asks.Count == 0)
            {
                _waitsSince = at;
            }

            _asks.Add(ask);
        }

        // the wait ends with the last of the open asks: overlapping ones count once
        public void Answer(string ask, DateTimeOffset at)
        {
            if (_asks.Remove(ask) && _asks.Count == 0)
            {
                _waited += at - _waitsSince;
            }
        }

        public double Minutes()
        {
            var waited = _asks.Count > 0 ? _waited + (Last - _waitsSince) : _waited;
            return ExactNumbers.Round(Math.Max(0, (Last - _start - waited).TotalMinutes), 2);
        }
    }
}
