using System.Text.Json.Nodes;
using Aiflow.Tools.Sessions;

namespace Aiflow.Tools.Tests;

/// <summary>The compactions and the turns of one session: from its transcript, from its event log, and what is kept.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class SessionActivityTests : IDisposable
{
    private const string Codex = "codex-00000001";
    private const string Claude = "claude-00000001";
    private const string Conversation = "11111111-2222-4333-8444-555555555555";
    private readonly TempEnv _env = new();

    public void Dispose() => _env.Dispose();

    [Fact]
    public void EachCodeOfADoneCompactionCountsAndAFailedOneDoesNot()
    {
        Log(Codex,
            Compaction("10:00", "context_compaction", "c1"),
            Compaction("10:01", "context_compaction", "c1"), // the end of the same one
            Compaction("10:05", "compacted"),
            Compaction("10:06", "compact_failed"),
            """{"type": "item.completed", "at": "2026-12-14T10:07:00Z", "code": "compacted"}""");

        Assert.Equal([At("10:00"), At("10:05")], SessionActivity.Compactions(Collect(Codex, Codex)));
    }

    [Fact]
    public void AClaudeSessionIsCountedFromItsTranscriptOnly()
    {
        Log(Claude, Compaction("10:00", "compacted"), Line("10:01", "turn_start", 1), Line("10:04", "turn_end", 1));
        var boundary = Boundary("u1", "09:59");
        _env.Transcript(Conversation + ".jsonl", boundary + Boundary("u2", "11:00")
            + """{"type":"system","subtype":"compact_boundary","uuid":"u3","isSidechain":true,"timestamp":"2026-12-14T11:01:00Z"}""" + "\n"
            + """{"type":"user","uuid":"u4","timestamp":"2026-12-14T11:02:00Z","message":{"content":"\"compact_boundary\""}}""" + "\n");
        _env.Transcript(Conversation + ".jsonl", boundary, project: "C--other"); // the history of a session moved to another folder

        var activity = Collect(Conversation, Claude);

        Assert.Equal([At("09:59"), At("11:00")], SessionActivity.Compactions(activity));
        Assert.Equal([(At("10:01"), 3.0)], SessionActivity.Turns(activity));
    }

    [Fact]
    public void ACopiedHistoryCountsForTheFirstSession()
    {
        const string resumed = "99999999-2222-4333-8444-555555555555";
        _env.Transcript(Conversation + ".jsonl", Boundary("u1", "09:59"));
        _env.Transcript(resumed + ".jsonl", Boundary("u1", "09:59") + Boundary("u2", "12:00"));
        var seen = new HashSet<string>();

        Assert.Equal([At("09:59")], SessionActivity.Compactions(SessionActivity.Collect(Conversation, [], null, seen)));
        Assert.Equal([At("12:00")], SessionActivity.Compactions(SessionActivity.Collect(resumed, [], null, seen)));
    }

    [Fact]
    public void TheWaitForAnAnswerIsNotWork()
    {
        Log(Codex,
            Line("10:00", "turn_start", 1),
            Ask("10:10", 1, "q1"),
            Answer("10:40", 1, "q1"),
            Line("10:50", "turn_end", 1));

        Assert.Equal([(At("10:00"), 20.0)], SessionActivity.Turns(Collect(Codex, Codex)));
    }

    [Fact]
    public void OverlappingAsksAreSubtractedOnce()
    {
        Log(Codex,
            Line("10:00", "turn_start", 1),
            Ask("10:10", 1, "q1"),
            Ask("10:15", 1, "q2"),
            Answer("10:20", 1, "q1"),
            Answer("10:30", 1, "q2"),
            Ask("10:40", 1, "q3"), // no answer: until the end of the turn
            Line("10:50", "turn_end", 1));

        Assert.Equal([(At("10:00"), 20.0)], SessionActivity.Turns(Collect(Codex, Codex)));
    }

    [Fact]
    public void ATurnWithoutAnEndLastsUntilItsLastLine()
    {
        Log(Codex,
            Line("10:00", "turn_start", 1),
            Line("10:07", "text", 1),
            Line("13:00", "turn_start", 2), // the session was started again
            Line("13:02", "text", 2),
            Line("18:00", "text", null)); // outside of the turn

        Assert.Equal([(At("10:00"), 7.0), (At("13:00"), 2.0)], SessionActivity.Turns(Collect(Codex, Codex)));
    }

    [Fact]
    public void ALogWithTheSameStampIsNotReadAgain()
    {
        var path = Log(Codex, Line("10:00", "turn_start", 1), Line("10:05", "turn_end", 1));
        var written = File.GetLastWriteTimeUtc(path);
        var first = Collect(Codex, Codex)!;

        File.WriteAllText(path, File.ReadAllText(path).Replace("10:05", "10:09", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, written);
        Assert.Equal([(At("10:00"), 5.0)], SessionActivity.Turns(Collect(Codex, Codex, first)));

        File.SetLastWriteTimeUtc(path, written.AddMinutes(1));
        Assert.Equal([(At("10:00"), 9.0)], SessionActivity.Turns(Collect(Codex, Codex, first)));
    }

    [Fact]
    public void WhatIsStoredStaysWhenTheLogIsGone()
    {
        var path = Log(Codex, Compaction("10:00", "compacted"), Line("10:00", "turn_start", 1), Line("10:05", "turn_end", 1));
        var first = Collect(Codex, Codex)!;
        File.Delete(path);

        Assert.True(JsonNode.DeepEquals(first, Collect(Codex, Codex, first)));
        Assert.Null(Collect(Codex, Codex));
    }

    private static JsonObject? Collect(string conversation, string hosted, JsonObject? stored = null) =>
        SessionActivity.Collect(conversation, [hosted], stored, new HashSet<string>());

    private static string At(string time) => $"2026-12-14T{time}:00Z";

    private static string Log(string sid, params string[] lines)
    {
        foreach (var line in lines)
        {
            HostedSessions.Append(sid, line);
        }

        return HostedSessions.EventLog(sid);
    }

    private static string Line(string time, string kind, int? turn, string more = "") =>
        $$"""{"kind": "{{kind}}", "at": "{{At(time)}}", "turn": {{turn?.ToString() ?? "null"}}{{more}}}""";

    private static string Ask(string time, int turn, string id) => Line(time, "ask", turn, $", \"id\": \"{id}\"");

    private static string Answer(string time, int turn, string id) => Line(time, "answer", turn, $", \"ask_id\": \"{id}\"");

    private static string Compaction(string time, string code, string? id = null) =>
        Line(time, "system", null, $", \"code\": \"{code}\"" + (id is null ? "" : $", \"id\": \"{id}\""));

    private static string Boundary(string uuid, string time) =>
        $$"""{"type":"system","subtype":"compact_boundary","uuid":"{{uuid}}","isSidechain":false,"timestamp":"{{At(time)}}"}""" + "\n";
}
