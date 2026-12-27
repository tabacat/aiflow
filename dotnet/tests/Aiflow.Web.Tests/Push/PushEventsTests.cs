using System.Globalization;
using System.Text;
using System.Text.Json;
using Aiflow.Core;
using Aiflow.Server.Push;
using Aiflow.Server.State;

namespace Aiflow.Server.Tests.Push;

public sealed class PushEventsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private static SnapshotEvent Event(string text, int minutesAgo = 0, string? task = "t1", string kind = "needs_input") =>
        new(Now.AddMinutes(-minutesAgo).ToString("O", CultureInfo.InvariantCulture), kind, task, text);

    /// <summary>The events the newest first, as in a snapshot.</summary>
    private static SnapshotProject Project(SnapshotEvent[] events, params string[] waiting) =>
        new("shop", "shop", false, events, waiting.ToHashSet());

    private static string[] TextsOf(List<SnapshotEvent> news) => [.. news.Select(e => e.Text)];

    [Fact]
    public void Every_kind_that_a_user_is_notified_of_is_in_one_group()
    {
        Assert.Equal(
            Settings.NotifyKinds.Except(Settings.NoToastKinds).Order(StringComparer.Ordinal),
            PushEvents.Groups.Values.SelectMany(k => k).Order(StringComparer.Ordinal));
        Assert.Null(PushEvents.GroupOf("cancelled"));
        Assert.Null(PushEvents.GroupOf("something_new"));
    }

    [Fact]
    public void First_look_only_remembers()
    {
        var (mark, news) = PushEvents.Look(null, Project([Event("a")], "t1"), Now);

        Assert.Single(mark!);
        Assert.Empty(news);
    }

    [Fact]
    public void First_event_of_a_project_that_had_none_is_news()
    {
        var (mark, _) = PushEvents.Look(null, Project([]), Now);
        Assert.NotNull(mark);

        Assert.Equal(["a"], TextsOf(PushEvents.Look(mark, Project([Event("a")]), Now).News));
    }

    [Fact]
    public void An_event_is_news_once_and_the_oldest_comes_first()
    {
        // two of them have the same second
        var project = Project([Event("c"), Event("b"), Event("a", 1)]);

        var (mark, news) = PushEvents.Look([], project, Now);

        Assert.Equal(["a", "b", "c"], TextsOf(news));
        var (again, none) = PushEvents.Look(mark, project, Now);
        Assert.Null(again);
        Assert.Empty(none);
    }

    [Fact]
    public void An_old_event_is_news_only_while_its_task_waits()
    {
        var project = Project([Event("old", 60, "t1"), Event("waits", 60, "t2"), Event("of the project", 60, null)], "t2");

        var (mark, news) = PushEvents.Look([], project, Now);

        Assert.Equal(["waits"], TextsOf(news));
        Assert.Equal(3, mark!.Count);
    }

    [Fact]
    public void A_project_that_could_not_be_read_changes_nothing()
    {
        var failed = new SnapshotProject("shop", "shop", true, [], new HashSet<string>());
        Assert.Null(PushEvents.Look(null, failed, Now).Mark);
        var good = Project([Event("a", 60)], "t1");
        var mark = PushEvents.Look([], good, Now).Mark;

        Assert.Null(PushEvents.Look(mark, failed, Now).Mark);
        Assert.Empty(PushEvents.Look(mark, good, Now).News);
    }

    [Fact]
    public void An_empty_list_forgets_nothing_and_only_the_oldest_above_the_limit_go()
    {
        IReadOnlyList<string> mark = [];
        for (var i = 0; i < 70; i++)
        {
            mark = PushEvents.Look(mark, Project([Event($"{i}b"), Event($"{i}a")]), Now).Mark!;
        }

        Assert.Equal(PushEvents.MarkSize, mark.Count);
        Assert.Null(PushEvents.Look(mark, Project([]), Now).Mark);
        Assert.Empty(PushEvents.Look(mark, Project([Event("69b"), Event("20a")]), Now).News);
        Assert.Single(PushEvents.Look(mark, Project([Event("0a")]), Now).News);
    }

    [Fact]
    public async Task Reader_takes_the_events_and_leaves_out_what_it_does_not_know()
    {
        const string body = """
            {"seq": 1, "now": "2026-12-07T15:00:00+03:00", "projects": [
              {"key": "shop", "name": "Web shop", "error": null,
               "tasks": [{"id": "t1", "needs": "answer"}, {"id": "t2", "needs": null}, {"id": 3, "needs": "x"}, 4],
               "events": [{"at": "2026-12-07T12:00:00Z", "kind": "error", "task": null, "text": "b"}, {"kind": "no time"}, 5]},
              {"key": "old", "error": "cannot be read", "tasks": [], "events": []},
              {"key": "bare"}]}
            """;

        var (snapshot, error) = await SnapshotReader.ReadAsync(Encoding.UTF8.GetBytes(body), CancellationToken.None);

        Assert.Null(error);
        Assert.Equal(Now, snapshot!.Now);
        Assert.Equal(["Web shop", "old", "bare"], snapshot.Projects.Select(p => p.Name));
        Assert.Equal([false, true, false], snapshot.Projects.Select(p => p.Failed));
        Assert.Equal(["t1"], snapshot.Projects[0].Waiting);
        Assert.Equal(new SnapshotEvent("2026-12-07T12:00:00Z", "error", null, "b"), Assert.Single(snapshot.Projects[0].Events));
    }

    [Fact]
    public void A_question_opens_the_chat_and_the_rest_the_task()
    {
        var texts = new PushTexts("en");
        PushNote Note(string kind, string? task, string text = "x") =>
            texts.Event(Event(text, 0, task, kind), PushEvents.GroupOf(kind)!, "node/shop", "Web shop");
        static string Of(PushNote note, string name) => JsonDocument.Parse(note.Payload).RootElement.GetProperty(name).GetString()!;

        var question = Note("needs_input", "t 1", "**Plan** ready\n\n1. Which one?");
        Assert.Equal("Web shop · A question of an agent", Of(question, "title"));
        Assert.Equal("Plan ready", Of(question, "body"));
        Assert.Equal("/?open=t%201&project=node%2Fshop", Of(question, "url"));
        Assert.Equal(32, question.Topic.Length);

        var plan = Note("plan_ready", "t 1");
        Assert.Equal("/?task=t%201&project=node%2Fshop", Of(plan, "url"));
        // the newer event of a task takes the place of the older one
        Assert.Equal((Of(question, "tag"), question.Topic), (Of(plan, "tag"), plan.Topic));
        Assert.NotEqual(Of(plan, "tag"), Of(Note("plan_ready", "t2"), "tag"));

        Assert.Equal("/", Of(Note("base_red", null), "url"));
        Assert.NotEqual(Of(Note("base_red", null), "tag"), Of(Note("paused", null), "tag"));
        // each failed step after the merge is told
        Assert.NotEqual(Of(Note("after_merge_failed", "t1", "a"), "tag"), Of(Note("after_merge_failed", "t1", "b"), "tag"));
    }

    public static TheoryData<string, SnapshotTask?, string?> Buttons => new()
    {
        { "plan_ready", new("plan_review", false, false, "v1", null), "approve v1" },
        { "plan_updated", new("plan_review", false, false, "v2", null), "approve v2" },
        { "plan_ready", new("plan_review", true, false, "v1", null), null }, // open questions
        { "plan_ready", new("plan_review", false, true, "v1", null), null }, // approved already
        { "plan_ready", new("in_progress", false, false, "v1", null), null },
        { "plan_ready", new("plan_review", false, false, null, null), null }, // an older node
        { "plan_ready", null, null },
        { "needs_input", new("plan_review", false, false, "v1", null), null },
        { "needs_human", new("needs_human", false, false, null, "s1"), "retry s1" },
        { "needs_human", new("needs_human", false, false, null, null), null },
        { "needs_human", new("planning", false, false, null, "s1"), null },
    };

    [Theory]
    [MemberData(nameof(Buttons))]
    public void A_button_is_there_only_when_it_can_work_now(string kind, SnapshotTask? row, string? button)
    {
        var note = new PushTexts("en").Event(Event("x", kind: kind), PushEvents.GroupOf(kind)!, "node/shop", "Web shop", row);

        var payload = JsonDocument.Parse(note.Payload).RootElement;
        Assert.Equal(button is not null, payload.TryGetProperty("act", out var act));
        Assert.Equal(button is not null, payload.TryGetProperty("actions", out var actions));
        if (button is not null)
        {
            Assert.Equal(button, act.GetProperty("action").GetString() + " " + act.GetProperty("value").GetString());
            Assert.Equal(("node/shop", "t1"), (act.GetProperty("project").GetString(), act.GetProperty("id").GetString()));
            Assert.Equal(act.GetProperty("action").GetString(), Assert.Single(actions.EnumerateArray()).GetProperty("action").GetString());
        }
    }

    [Fact]
    public async Task Reader_takes_what_the_buttons_need()
    {
        const string body = """
            {"seq": 1, "now": "2026-12-07T15:00:00+03:00", "projects": [{"key": "shop", "tasks": [
              {"id": "t1", "state": "plan_review", "questions": ["a"], "plan_approved": true, "plan_at": "v1", "stop_at": null},
              {"id": "t2", "state": "needs_human", "questions": [], "plan_approved": false, "plan_at": null, "stop_at": "s1"},
              {"id": "t3", "state_at": "x"}, {"id": "t3", "state": "second"}]}]}
            """;

        var (snapshot, _) = await SnapshotReader.ReadAsync(Encoding.UTF8.GetBytes(body), CancellationToken.None);

        var tasks = snapshot!.Projects[0].Tasks;
        Assert.Equal(new SnapshotTask("plan_review", true, true, "v1", null), tasks["t1"]);
        Assert.Equal(new SnapshotTask("needs_human", false, false, null, "s1"), tasks["t2"]);
        Assert.Equal(new SnapshotTask(null, false, false, null, null), tasks["t3"]);
    }

    [Fact]
    public void A_payload_always_fits_into_a_push_message()
    {
        var note = new PushTexts("ru").Event(
            Event(new string('я', 5000), 0, new string('з', 200), "plan_ready"), PushEvents.Plan, new string('n', 43) + "/" + new string('p', 64),
            new string('ж', 500), new SnapshotTask("plan_review", false, false, "2026-12-07T12:00:00+00:00", null));

        Assert.Contains("\"act\"", note.Payload, StringComparison.Ordinal);
        Assert.InRange(Encoding.UTF8.GetByteCount(note.Payload), 1, PushEncryption.MaxPlaintext);
    }
}
