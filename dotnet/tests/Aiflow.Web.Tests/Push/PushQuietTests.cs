using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Aiflow.Server.Data;
using Aiflow.Server.Push;
using Aiflow.Server.Tests.Nodes;

namespace Aiflow.Server.Tests.Push;

/// <summary>The quiet change of a notification whose task no longer waits for the user.</summary>
public sealed class PushQuietTests : IDisposable
{
    private readonly PushCase _case = new();
    private readonly TestNode _node = new();
    private readonly PushBrowser _browser = new();
    private string _token = string.Empty;
    private HttpClient? _user;

    public void Dispose()
    {
        _user?.Dispose();
        _browser.Dispose();
        _node.Dispose();
        _case.Dispose();
    }

    private async Task ReadyAsync()
    {
        _token = await _case.Host.ApprovedTokenAsync(_node);
        await PutAsync(null, "in_progress");
        _user = await _case.Host.UserAsync();
        await PushCase.SubscribeAsync(_user, _browser);
    }

    /// <summary>A snapshot with the task <c>t1</c> and its new events.</summary>
    private Task PutAsync(string? needs, string state, params object[] events) =>
        _case.PutAsync(_token, PushCase.WithTasks("shop", events, new { id = "t1", state, needs }));

    private Task AskAsync(string text = "a") => PutAsync("answer", "in_progress", _case.Event("needs_input", "t1", text));

    private Task AnswerAsync() => PutAsync(null, "in_progress");

    private async Task<string[]> BodiesAsync(PushBrowser? browser = null) =>
        [.. (await _case.ReceivedAsync(browser ?? _browser)).Select(m => m.GetProperty("body").GetString()!)];

    private List<PushShown> Rows() => _case.Host.WithDb(db => db.PushShown.ToList());

    private void Busy() => _case.Service.Status(HttpStatusCode.ServiceUnavailable);

    private Task<HttpResponseMessage> GoneAsync(HttpClient user, string tag) =>
        user.PostAsJsonAsync("/api/push/devices/gone", new { endpoint = _browser.Endpoint, tag });

    [Fact]
    public async Task An_answered_question_changes_its_notification_once_and_without_a_sound()
    {
        await ReadyAsync();
        await AskAsync();
        var first = Assert.Single(await _case.ReceivedAsync(_browser));

        await AnswerAsync();
        await AnswerAsync();
        Assert.Equal(_case.Host.Time.Now.UtcDateTime + PushQueue.QuietDelay, Assert.Single(_case.Queue()).NextAttemptAt);
        _case.Advance(PushQueue.QuietDelay);

        var messages = await _case.ReceivedAsync(_browser);
        Assert.Equal(2, messages.Count);
        Assert.Equal("No longer needed: a", messages[1].GetProperty("body").GetString());
        Assert.True(messages[1].GetProperty("quiet").GetBoolean());
        Assert.False(first.TryGetProperty("quiet", out _));
        foreach (var name in new[] { "tag", "title", "url" })
        {
            Assert.Equal(first.GetProperty(name).GetString(), messages[1].GetProperty(name).GetString());
        }

        await AnswerAsync();
        Assert.Empty(_case.Queue());
        Assert.Empty(Rows());
    }

    [Fact]
    public async Task A_task_that_begins_to_wait_after_its_event_counts_from_then()
    {
        await ReadyAsync();
        await PutAsync(null, "plan_review", _case.Event("plan_ready", "t1", "plan")); // the planner still ends its turn
        await PutAsync(null, "plan_review");
        Assert.Equal(["plan"], await BodiesAsync());

        await PutAsync("approve", "plan_review");
        await AnswerAsync();
        _case.Advance(PushQueue.QuietDelay);

        Assert.Equal(["plan", "No longer needed: plan"], await BodiesAsync());
    }

    [Fact]
    public async Task A_task_that_waits_again_or_has_a_new_event_takes_the_change_back()
    {
        await ReadyAsync();
        await AskAsync();
        await BodiesAsync();

        await AnswerAsync();
        await PutAsync("answer", "in_progress");
        Assert.Empty(_case.Queue());

        await AnswerAsync();
        await AskAsync("b");
        Assert.Equal(["a", "b"], await BodiesAsync());

        await AnswerAsync();
        _case.Advance(PushQueue.QuietDelay);
        Assert.Equal(["a", "b", "No longer needed: b"], await BodiesAsync());
    }

    [Fact]
    public async Task A_message_that_was_not_sent_goes_and_a_device_without_a_notification_gets_nothing()
    {
        await ReadyAsync();
        Busy();
        await AskAsync();
        await PushCase.Until(() => _case.Queue() is [{ Attempts: 1 }]);

        await AnswerAsync();
        _case.Service.Answer = null;
        _case.Advance(PushQueue.QuietDelay);

        Assert.Equal(["a"], await BodiesAsync()); // the refused try
        Assert.Empty(Rows());
    }

    [Fact]
    public async Task An_older_notification_is_changed_although_the_newer_one_was_not_sent()
    {
        await ReadyAsync();
        await AskAsync();
        await BodiesAsync();
        Busy();
        await AskAsync("b");
        await PushCase.Until(() => _case.Queue() is [{ Attempts: 1 }]);

        await AnswerAsync();
        _case.Service.Answer = null;
        _case.Advance(PushQueue.QuietDelay);

        Assert.Equal(["a", "b", "No longer needed: b"], await BodiesAsync());
    }

    [Fact]
    public async Task An_answer_while_the_message_is_on_its_way_changes_it_afterwards()
    {
        await ReadyAsync();
        var sent = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _case.Service.Answer = (_, _) => sent.Task;
        await AskAsync();
        await PushCase.Until(() => _case.Service.Count == 1);

        await AnswerAsync();
        _case.Service.Answer = null;
        sent.SetResult(new HttpResponseMessage(HttpStatusCode.Created));
        await PushCase.Until(() => Rows() is [{ Shown: true }]);
        _case.Advance(PushQueue.QuietDelay);

        Assert.Equal(["a", "No longer needed: a"], await BodiesAsync());
    }

    [Fact]
    public async Task Only_a_device_that_has_the_notification_gets_the_change()
    {
        await ReadyAsync();
        using var second = new PushBrowser();
        var id = await PushCase.SubscribeAsync(_user!, second);
        await _user!.PatchAsJsonAsync($"/api/push/devices/{id}", new { events = new[] { "plan" } });

        await AskAsync();
        await BodiesAsync();
        await AnswerAsync();
        _case.Advance(PushQueue.QuietDelay);

        Assert.Equal(["a", "No longer needed: a"], await BodiesAsync());
        Assert.Empty(_case.Service.To(second));
    }

    [Fact]
    public async Task A_merged_task_changes_the_notification_only_where_the_merge_is_not_told()
    {
        await ReadyAsync();
        using var second = new PushBrowser();
        var id = await PushCase.SubscribeAsync(_user!, second);
        await _user!.PatchAsJsonAsync($"/api/push/devices/{id}", new { events = new[] { "plan", "finished" } });
        await PutAsync(null, "plan_review", _case.Event("plan_ready", "t1", "plan")); // it has never waited in a snapshot
        await BodiesAsync();

        await PutAsync(null, "merged", _case.Event("merged", "t1", "done"));
        await PushCase.Until(() => _case.Queue() is [{ Quiet: true }]);
        _case.Advance(PushQueue.QuietDelay);

        Assert.Equal(["plan", "No longer needed: plan"], await BodiesAsync());
        Assert.Equal(["plan", "done"], await BodiesAsync(second));
        Assert.Empty(Rows());
    }

    [Fact]
    public async Task An_event_after_a_message_of_another_group_in_one_snapshot_is_followed_again()
    {
        await ReadyAsync();
        await _user!.PatchAsJsonAsync($"/api/push/devices/{_case.Devices()[0].Id}", new { events = new[] { "question", "finished" } });
        await AskAsync();
        await BodiesAsync();

        await PutAsync("answer", "in_progress", _case.Event("needs_input", "t1", "b"), _case.Event("answered", "t1", "note"));
        await AnswerAsync();

        Assert.Equal("b", Assert.Single(Rows()).Body);
    }

    [Fact]
    public async Task A_snapshot_that_does_not_know_the_task_changes_nothing()
    {
        await ReadyAsync();
        await AskAsync();
        await BodiesAsync();

        await _case.PutAsync(_token, PushCase.Failed("shop"));
        await _case.PutAsync(_token, PushCase.Project("shop", []));
        await _case.PutAsync(_token);

        Assert.Empty(_case.Queue());
        Assert.Single(Rows());
    }

    [Fact]
    public async Task A_notification_that_the_user_has_removed_does_not_come_back()
    {
        await ReadyAsync();
        await AskAsync();
        var tag = Assert.Single(await _case.ReceivedAsync(_browser)).GetProperty("tag").GetString()!;
        await AnswerAsync();
        Assert.Single(_case.Queue());

        using var bob = await _case.Host.UserAsync("bob");
        Assert.Equal(HttpStatusCode.NotFound, (await GoneAsync(bob, tag)).StatusCode);
        Assert.Single(_case.Queue());
        Assert.Equal(HttpStatusCode.BadRequest, (await _user!.PostAsJsonAsync("/api/push/devices/gone", new { endpoint = _browser.Endpoint })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await GoneAsync(_user!, tag)).StatusCode);
        Assert.Empty(_case.Queue());
        Assert.Empty(Rows());
        Assert.Equal(HttpStatusCode.OK, (await GoneAsync(_user!, tag)).StatusCode);
    }

    [Fact]
    public async Task A_new_event_that_was_not_sent_yet_survives_the_removal_of_the_older_notification()
    {
        await ReadyAsync();
        await AskAsync();
        var tag = Assert.Single(await _case.ReceivedAsync(_browser)).GetProperty("tag").GetString()!;
        Busy();
        await AskAsync("b");
        await PushCase.Until(() => _case.Queue() is [{ Attempts: 1 }]);

        await GoneAsync(_user!, tag);
        Assert.False(Assert.Single(Rows()).Shown);
        Assert.Single(_case.Queue());

        await AnswerAsync(); // now the device shows nothing
        _case.Service.Answer = null;
        _case.Advance(PushQueue.QuietDelay);
        Assert.Equal(["a", "b"], await BodiesAsync());
    }

    [Fact]
    public async Task A_notification_of_30_days_is_forgotten()
    {
        await ReadyAsync();
        await AskAsync();
        await BodiesAsync();

        _case.Advance(PushDelivery.ShownLifetime);

        await PushCase.Until(() => Rows().Count == 0);
    }

    [Fact]
    public async Task The_button_of_a_plan_comes_with_what_it_does()
    {
        await ReadyAsync();
        await _case.PutAsync(_token, PushCase.WithTasks(
            "shop", [_case.Event("plan_ready", "t1", "plan")],
            new { id = "t1", state = "plan_review", questions = Array.Empty<string>(), plan_approved = false, plan_at = "v1" }));

        var act = Assert.Single(await _case.ReceivedAsync(_browser)).GetProperty("act");

        Assert.Equal(
            JsonSerializer.Serialize(new { action = "approve", project = _node.NodeId + "/shop", id = "t1", value = "v1" }), act.GetRawText());
    }
}
