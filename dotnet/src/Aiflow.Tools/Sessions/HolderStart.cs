using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.Tools.Sessions;

/// <summary>
/// A message for the agent; <paramref name="Source"/>: <c>queue</c>, <c>panel</c> or <c>answer</c>.
/// <paramref name="Note"/>: words for the agent only, after the text. <paramref name="Edits"/>: the stopped turn whose place
/// the message takes. <paramref name="WithAnswer"/>: an open question of the agent stays open, the message waits for its end
/// and leaves the record only after the agent has accepted it.
/// </summary>
public sealed record PendingMessage(string Id, string Text, string Source, string? Note = null, MessageEdit? Edits = null, bool WithAnswer = false);

/// <summary>What became of a message that waited in the record of its session.</summary>
public enum WaitState
{
    /// <summary>The agent has not got it yet.</summary>
    Waits,

    /// <summary>The agent has it.</summary>
    Given,

    /// <summary>The session was stopped or removed before the agent got it.</summary>
    Lost,
}

/// <summary>
/// The stopped turn number <paramref name="Turn"/> of the log, as the user can change it. <paramref name="Ref"/> is the
/// agent's own id of the message that began it: the agent forgets that message and all after it. Null: the agent keeps
/// it, and the new text goes to it as a correction.
/// </summary>
public sealed record MessageEdit(long Turn, string? Ref)
{
    /// <summary>The edit of a JSON <c>{ turn, ref }</c>; null when it is not one.</summary>
    public static MessageEdit? From(JsonNode? json) => json is JsonObject o && JsonRead.Int(o["turn"]) is { } turn
        ? new MessageEdit(turn, JsonRead.AsString(o["ref"]) is { Length: > 0 } r ? r : null)
        : null;
}

/// <summary>
/// The start of a holder in the record of its session. <c>starting</c>, <c>{ id, pid, at }</c>, is the claim of a start:
/// while it is valid, no other holder is started. <c>pending</c>, a list of
/// <c>{ id, text, source, note?, edits?, with_answer? }</c>, has the messages the agent has not accepted yet: the service adds them, the holder sends and removes them. An older aiflow
/// wrote one message as <c>pending_prompt</c> and <c>pending_source</c>. <c>edit</c>, <c>{ turn, ref }</c>, is written by
/// the holder when the user has stopped the last turn.
/// <c>limit_wait</c>, <c>{ at, text?, resets_at?, tries, now? }</c>, is written by the holder when a turn ended at the usage
/// limit: <c>text</c> is the error, <c>resets_at</c> the reset in Unix seconds, <c>tries</c> the attempts in a row. A new
/// start leaves <c>at</c> and <c>tries</c> of it, and the first turn that ends without that error removes it.
/// </summary>
public static class HolderStart
{
    /// <summary>A start that takes longer than this is given up: the next message starts another holder.</summary>
    public const double LimitMinutes = 15;

    /// <summary>The attempts in a row that end at the usage limit before aiflow stops sending by itself.</summary>
    public const int LimitTries = 3;

    // after the reset, as the pause of the queue: the clocks of two machines are not the same
    private const double AfterResetMinutes = 2;

    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>Writes the claim of this process.</summary>
    public static void Claim(JsonObject record, string id) => record["starting"] = new JsonObject
    {
        ["id"] = id,
        ["pid"] = Environment.ProcessId,
        ["at"] = Time.Iso(),
    };

    /// <summary>The claim in the record is <paramref name="id"/>.</summary>
    public static bool Is(JsonObject record, string id) => JsonRead.AsString((record["starting"] as JsonObject)?["id"]) == id;

    /// <summary>The process of the claim, dead or alive; null without a claim.</summary>
    public static long? Pid(JsonObject record) => JsonRead.Int((record["starting"] as JsonObject)?["pid"]);

    /// <summary>A start is in progress: its process lives and it is not too old.</summary>
    public static bool Valid(JsonObject record, Func<long, bool> alive) =>
        Pid(record) is { } pid && (pid == Environment.ProcessId || alive(pid))
        && Time.AgeMinutes(JsonRead.AsString(record["starting"]!["at"])) < LimitMinutes;

    /// <summary>
    /// The messages of any source that the agent has not got: those that wait in the holder for a pause of the agent or for
    /// the answer to its question (<c>queued</c>), and without a holder and a start also those that no agent has accepted.
    /// </summary>
    public static List<PendingMessage> Queued(JsonObject record)
    {
        var all = Messages(record["queued"]);
        if (record["holder"] is not JsonObject && record["starting"] is not JsonObject)
        {
            all = all.Concat(Pending(record));
        }

        return [.. all.DistinctBy(m => m.Id)];
    }

    /// <summary>The messages of <see cref="Queued"/> that the user can take back: only the user's own ones.</summary>
    public static List<PendingMessage> Waiting(JsonObject record) => [.. Queued(record).Where(m => m.Source == "panel")];

    /// <summary>
    /// The messages of any source that a start in progress is about to give the agent. The holder writes one to the log
    /// (a <c>user</c> line with its id in <c>messages</c>) before it leaves this list.
    /// </summary>
    public static List<PendingMessage> Arriving(JsonObject record)
    {
        if (record["starting"] is not JsonObject)
        {
            return [];
        }

        // one that the new holder has put into its queue is in both lists for a moment
        var queued = Messages(record["queued"]).Select(m => m.Id).ToHashSet();
        return [.. Pending(record).Where(m => !queued.Contains(m.Id))];
    }

    /// <summary>
    /// What became of the <c>with_answer</c> message <paramref name="id"/> that waited in <paramref name="record"/> (null:
    /// there is no record any more). The holder removes the id only after the agent has accepted the message, and a stop puts
    /// it into <c>dropped</c>.
    /// </summary>
    public static WaitState StateOf(JsonObject? record, string id) =>
        record is null || (record["dropped"] as JsonArray ?? []).Any(x => JsonRead.AsString(x) == id) ? WaitState.Lost
        : Messages(record["queued"]).Concat(Pending(record)).Any(m => m.Id == id) ? WaitState.Waits
        : WaitState.Given;

    /// <summary>Removes a message from <see cref="Waiting"/>; null when it is not there.</summary>
    public static PendingMessage? Remove(JsonObject record, string id)
    {
        if (Waiting(record).Find(m => m.Id == id) is not { } message)
        {
            return null;
        }

        record["queued"] = Array(Messages(record["queued"]).Where(m => m.Id != id));
        SetPending(record, Pending(record).Where(m => m.Id != id));
        return message;
    }

    /// <summary>The last turn, when the user stopped it and can change its message; null: there is nothing to change.</summary>
    public static MessageEdit? Edit(JsonObject record) => MessageEdit.From(record["edit"]);

    /// <summary>
    /// A message waits for the next turn that is not itself an edit of the turn number <paramref name="turn"/>. That turn
    /// cannot be changed then: the next holder would send both as one message in the place of the old one.
    /// </summary>
    public static bool AnotherWaits(JsonObject record, long turn) =>
        Messages(record["queued"]).Concat(Pending(record)).Any(m => m.Edits?.Turn != turn);

    /// <summary>A message of any source is not with the agent yet.</summary>
    public static bool AnyWaits(JsonObject record) => Messages(record["queued"]).Any() || Pending(record).Count > 0;

    /// <summary>The messages the agent has not accepted, the oldest first.</summary>
    public static List<PendingMessage> Pending(JsonObject record)
    {
        var messages = Messages(record["pending"]);
        return JsonRead.AsString(record["pending_prompt"]) is { Length: > 0 } old
            ? [new PendingMessage("pending_prompt", old, JsonRead.AsString(record["pending_source"]) ?? "queue"), .. messages]
            : [.. messages];
    }

    public static void SetPending(JsonObject record, IEnumerable<PendingMessage> messages)
    {
        record["pending"] = Array(messages);
        record.Remove("pending_prompt");
        record.Remove("pending_source");
    }

    /// <summary>
    /// When the messages that wait for the end of the usage limit are due: the reset time of the CLI, else the one in the
    /// words of the error, else <c>rate_limit_pause_minutes</c> of the project after the error; two minutes later. Null: the
    /// record does not wait.
    /// </summary>
    public static DateTimeOffset? SendAt(JsonObject record, string? home = null)
    {
        if (record["limit_wait"] is not JsonObject wait || Time.ParseIso(JsonRead.AsString(wait["at"])) is not { } at)
        {
            return null;
        }

        return JsonRead.Truthy(wait["now"]) ? at : ResetAt(record, wait, at, home).AddMinutes(AfterResetMinutes);
    }

    private static DateTimeOffset ResetAt(JsonObject record, JsonObject wait, DateTimeOffset at, string? home)
    {
        var reset = ToldReset(wait, at) ?? ApiErrors.ResetTime(JsonRead.AsString(wait["text"]), at);
        return reset > at ? reset.Value : at.AddMinutes(PauseMinutes(record, home));
    }

    // the reset time that the CLI gave as a number; a date that no calendar has is not one
    private static DateTimeOffset? ToldReset(JsonObject wait, DateTimeOffset at) =>
        JsonRead.Int(wait["resets_at"]) is > 0 and < 253_402_300_799 and var seconds && DateTimeOffset.FromUnixTimeSeconds(seconds) is var told && told > at
            ? told : null;

    /// <summary>
    /// The usage limit at which the last turn ended, for the queue: <c>{ at, text, reset }</c>, <c>reset</c> is always a
    /// time. Null: the turn did not end at the limit. A limit without a reset time of the CLI can be only words of the
    /// error, so after <see cref="LimitTries"/> attempts in a row it does not count any more.
    /// </summary>
    public static JsonObject? Limit(JsonObject record, string? home = null)
    {
        if (!AtLimit(record) || record["limit_wait"] is not JsonObject wait || Time.ParseIso(JsonRead.AsString(wait["at"])) is not { } at
            || (GaveUp(record) && ToldReset(wait, at) is null))
        {
            return null;
        }

        return new JsonObject
        {
            ["at"] = Time.Iso(at),
            ["text"] = wait["text"]!.DeepClone(),
            ["reset"] = Time.Iso(ResetAt(record, wait, at, home)),
        };
    }

    /// <summary>The last turn ended at the usage limit, and no other attempt was made since.</summary>
    public static bool AtLimit(JsonObject record) => JsonRead.AsString((record["limit_wait"] as JsonObject)?["text"]) is { Length: > 0 };

    /// <summary>A new message of the user does not start the agent now: the usage limit is not reset yet.</summary>
    public static bool Waits(JsonObject record, DateTimeOffset now, string? home = null) => AtLimit(record) && SendAt(record, home) > now;

    /// <summary>aiflow does not send the messages by itself any more: the limit was there at each of the last attempts.</summary>
    public static bool GaveUp(JsonObject record) =>
        JsonRead.Int((record["limit_wait"] as JsonObject)?["tries"]) >= LimitTries && !JsonRead.Truthy(record["limit_wait"]!["now"]);

    /// <summary>
    /// Another attempt is made, by a start or in vain: the holder writes the result, and without one (the computer went
    /// down) the next attempt is due after the usual pause.
    /// </summary>
    public static void Attempt(JsonObject record)
    {
        if (record["limit_wait"] is JsonObject wait)
        {
            record["limit_wait"] = new JsonObject { ["at"] = Time.Iso(), ["tries"] = (JsonRead.Int(wait["tries"]) ?? 0) + 1 };
        }
    }

    /// <summary>The waiting messages are due at once: another model can have a limit of its own.</summary>
    public static void EndWait(JsonObject record)
    {
        if (record["limit_wait"] is JsonObject)
        {
            record["limit_wait"] = new JsonObject { ["at"] = Time.Iso(), ["tries"] = 0, ["now"] = true };
        }
    }

    private static double PauseMinutes(JsonObject record, string? home)
    {
        const double usual = 30;
        try
        {
            return (JsonRead.AsString(record["root"]) ?? JsonRead.AsString(record["cwd"])) is { Length: > 0 } root
                && JsonRead.Float(new Store(root, home: home).Config()["rate_limit_pause_minutes"]) is > 0 and var minutes
                ? minutes : usual;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or AiflowError)
        {
            return usual;
        }
    }

    // more than a session ever has waiting at once
    private const int DroppedKept = 100;

    /// <summary>
    /// Drops the claim, the messages and the wait for the limit: the holder of that start ends without a turn. The ids of
    /// the <c>with_answer</c> messages among them go into <c>dropped</c>: their sender sends them again.
    /// </summary>
    public static void Clear(JsonObject record)
    {
        var lost = Messages(record["queued"]).Concat(Pending(record)).Where(m => m.WithAnswer).Select(m => m.Id).ToList();
        if (lost.Count > 0)
        {
            var ids = (record["dropped"] as JsonArray ?? []).Select(JsonRead.Str).Concat(lost).Distinct().TakeLast(DroppedKept);
            record["dropped"] = new JsonArray([.. ids.Select(id => (JsonNode?)id)]);
        }

        record["starting"] = null;
        record.Remove("limit_wait");
        record["queued"] = new JsonArray();
        SetPending(record, []);
    }

    private static IEnumerable<PendingMessage> Messages(JsonNode? list) => (list as JsonArray ?? []).OfType<JsonObject>()
        .Select(m => new PendingMessage(JsonRead.Str(m["id"]), JsonRead.Str(m["text"]), JsonRead.AsString(m["source"]) ?? "queue",
            JsonRead.AsString(m["note"]), MessageEdit.From(m["edits"]), JsonRead.Truthy(m["with_answer"])));

    private static JsonArray Array(IEnumerable<PendingMessage> messages) => [.. messages.Select(m =>
    {
        var json = new JsonObject { ["id"] = m.Id, ["text"] = m.Text, ["source"] = m.Source };
        if (m.Note is not null)
        {
            json["note"] = m.Note;
        }

        if (m.Edits is { } edits)
        {
            json["edits"] = new JsonObject { ["turn"] = edits.Turn, ["ref"] = edits.Ref };
        }

        if (m.WithAnswer)
        {
            json["with_answer"] = true;
        }

        return (JsonNode?)json;
    })];
}
