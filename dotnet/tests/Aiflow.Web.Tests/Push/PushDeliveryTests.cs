using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Aiflow.Server.Push;
using Aiflow.Server.Tests.Nodes;

namespace Aiflow.Server.Tests.Push;

/// <summary>From the snapshot of a node to the push service.</summary>
public sealed class PushDeliveryTests : IDisposable
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private readonly PushCase _case = new();
    private readonly TestNode _node = new();
    private readonly PushBrowser _browser = new();

    public void Dispose()
    {
        _browser.Dispose();
        _node.Dispose();
        _case.Dispose();
    }

    /// <summary>A node whose empty project <c>shop</c> the server knows, and a device of alice.</summary>
    private async Task<(string Token, HttpClient User)> ReadyAsync()
    {
        var token = await _case.Host.ApprovedTokenAsync(_node);
        await _case.PutAsync(token, PushCase.Project("shop", []));
        var user = await _case.Host.UserAsync();
        await PushCase.SubscribeAsync(user, _browser);
        return (token, user);
    }

    private Task AskAsync(string token, string text = "a") => _case.PutAsync(token, PushCase.Project("shop", [_case.Event("needs_input", "t1", text)], "t1"));

    [Fact]
    public async Task An_event_comes_once_with_the_headers_of_the_standard()
    {
        var (token, user) = await ReadyAsync();
        using var _ = user;
        var project = PushCase.Project("shop", [_case.Event("needs_input", "t1", "Which one")], "t1");

        await _case.PutAsync(token, project);
        await _case.PutAsync(token, project);

        var message = Assert.Single(await _case.ReceivedAsync(_browser));
        Assert.Equal("shop · A question of an agent", message.GetProperty("title").GetString());
        Assert.Equal($"/?open=t1&project={_node.NodeId}%2Fshop", message.GetProperty("url").GetString());
        var headers = _case.Service.To(_browser)[0].Headers;
        Assert.Equal("86400", headers["TTL"]);
        Assert.Equal("high", headers["Urgency"]);
        Assert.Equal(32, headers["Topic"].Length);
        Assert.Equal("aes128gcm", headers["Content-Encoding"]);
        Assert.StartsWith("vapid t=", headers["Authorization"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Events_from_before_the_first_device_and_an_older_snapshot_are_not_sent()
    {
        var token = await _case.Host.ApprovedTokenAsync(_node);
        var old = _case.Event("needs_input", "t1", "old");
        await _case.PutAsync(token, PushCase.Project("shop", []));
        await _case.PutAsync(token, PushCase.Project("shop", [old], "t1"));
        using var user = await _case.Host.UserAsync();
        await PushCase.SubscribeAsync(user, _browser);

        await _case.PutAsync(token, PushCase.Project("shop", [old], "t1"));
        var late = await _case.Host.PutStateAsync(token, new
        {
            seq = 1,
            now = _case.Host.Time.Now,
            projects = new[] { PushCase.Project("shop", [_case.Event("needs_input", "t1", "late")], "t1") },
        });

        Assert.Equal(HttpStatusCode.OK, late.Status);
        Assert.Empty(_case.Queue());
        Assert.Equal(0, _case.Service.Count);
    }

    [Fact]
    public async Task After_a_reconnect_only_what_still_waits_is_sent_and_an_error_entry_repeats_nothing()
    {
        var (token, user) = await ReadyAsync();
        using var _ = user;
        var project = PushCase.Project(
            "shop", [_case.Event("needs_input", "t1", "waits", Hour), _case.Event("plan_ready", "t2", "answered already", Hour)], "t1");

        await _case.PutAsync(token, project);
        Assert.Equal("waits", Assert.Single(await _case.ReceivedAsync(_browser)).GetProperty("body").GetString());

        await _case.PutAsync(token, PushCase.Failed("shop"));
        await _case.PutAsync(token, project);

        Assert.Empty(_case.Queue());
        Assert.Single(_case.Service.To(_browser));
    }

    [Fact]
    public async Task A_device_gets_only_its_groups_and_projects()
    {
        var (token, user) = await ReadyAsync();
        using var _ = user;
        using var second = new TestNode("second");
        var other = await _case.Host.ApprovedTokenAsync(second);
        // another computer has a project with the same key
        await _case.PutAsync(other, PushCase.Project("shop", []));
        await user.PatchAsJsonAsync(
            $"/api/push/devices/{_case.Devices()[0].Id}", new { events = new[] { "finished" }, projects = new[] { _node.NodeId + "/shop" } });

        await _case.PutAsync(other, PushCase.Project("shop", [_case.Event("merged", "t1", "of the other computer")]));
        await _case.PutAsync(token, PushCase.Project(
            "shop", [_case.Event("merged", "t1", "merged"), _case.Event("needs_input", "t2", "a question"), _case.Event("cancelled", "t3", "no group")]));

        Assert.Equal("merged", Assert.Single(await _case.ReceivedAsync(_browser)).GetProperty("body").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task A_subscription_that_is_gone_is_deleted(HttpStatusCode status)
    {
        var (token, user) = await ReadyAsync();
        using var _ = user;
        _case.Service.Status(status);

        await AskAsync(token);

        await PushCase.Until(() => _case.Devices().Count == 0);
        Assert.Empty(_case.Queue());
    }

    [Fact]
    public async Task A_busy_push_service_is_asked_again_when_it_says()
    {
        var (token, user) = await ReadyAsync();
        using var _ = user;
        _case.Service.Answer = (_, _) =>
        {
            var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            busy.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
            return Task.FromResult(busy);
        };
        await AskAsync(token);
        await PushCase.Until(() => _case.Queue() is [{ Attempts: 1 }]);
        Assert.Equal(_case.Host.Time.Now.UtcDateTime.AddMinutes(5), _case.Queue()[0].NextAttemptAt);

        // a later message waits behind the first one
        await AskAsync(token, "b");
        _case.Service.Answer = null;
        _case.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(["a", "a", "b"], (await _case.ReceivedAsync(_browser)).Select(m => m.GetProperty("body").GetString()));
        Assert.Null(_case.Devices()[0].LastError);
    }

    [Fact]
    public async Task A_failing_push_service_is_asked_less_and_less_often_until_the_message_is_out_of_date()
    {
        var (token, user) = await ReadyAsync();
        using var _ = user;
        var answers = new Queue<Func<HttpResponseMessage>>(
        [
            () => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            () => throw new HttpRequestException(HttpRequestError.ConnectionError),
            () => throw new TaskCanceledException("no answer in time"),
        ]);
        _case.Service.Answer = (_, _) => Task.FromResult(answers.TryDequeue(out var next) ? next() : new HttpResponseMessage(HttpStatusCode.BadGateway));
        await AskAsync(token);

        foreach (var (attempt, seconds) in new[] { (1, 30), (2, 60), (3, 120), (4, 240), (5, 480), (6, 600), (7, 600) })
        {
            await PushCase.Until(() => _case.Queue() is [var m] && m.Attempts == attempt);
            Assert.Equal(_case.Host.Time.Now.UtcDateTime.AddSeconds(seconds), _case.Queue()[0].NextAttemptAt);
            _case.Advance(TimeSpan.FromSeconds(seconds));
        }

        _case.Advance(PushQueue.Lifetime);
        await PushCase.Until(() => _case.Queue().Count == 0);
        Assert.Single(_case.Devices());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    public async Task Another_answer_drops_the_message_and_is_kept_as_the_last_error(HttpStatusCode status)
    {
        var (token, user) = await ReadyAsync();
        using var _ = user;
        _case.Service.Status(status);

        await AskAsync(token);

        await PushCase.Until(() => _case.Devices()[0].LastError is not null);
        Assert.Equal($"{PushBrowser.Host}: HTTP {(int)status}", _case.Devices()[0].LastError);
        Assert.Empty(_case.Queue());
        Assert.Single(_case.Service.To(_browser));

        // the next one that comes through ends it
        _case.Service.Answer = null;
        await AskAsync(token, "b");
        await PushCase.Until(() => _case.Devices()[0].LastError is null);
    }

    [Fact]
    public async Task A_push_service_that_hangs_delays_neither_the_node_nor_another_device()
    {
        var (token, user) = await ReadyAsync();
        using var _ = user;
        using var second = new PushBrowser { Endpoint = "https://updates.push.services.mozilla.com/wpush/v2/abc" };
        await PushCase.SubscribeAsync(user, second);
        _case.Service.Answer = async (url, ct) =>
        {
            if (url == _browser.Endpoint)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            return new HttpResponseMessage(HttpStatusCode.Created);
        };

        await AskAsync(token).WaitAsync(TimeSpan.FromSeconds(5));
        await PushCase.Until(() => _case.Service.To(_browser).Count == 1 && _case.Service.To(second).Count == 1);
        await AskAsync(token, "b").WaitAsync(TimeSpan.FromSeconds(5));

        await PushCase.Until(() => _case.Service.To(second).Count == 2);
        Assert.Single(_case.Service.To(_browser));
    }

    [Fact]
    public async Task When_the_sign_in_ends_the_device_is_told_once_and_a_new_one_goes_on_with_its_settings()
    {
        var (token, user) = await ReadyAsync();
        using var _ = user;
        await user.PatchAsJsonAsync($"/api/push/devices/{_case.Devices()[0].Id}", new { events = new[] { "question", "queue" } });

        _case.Advance(TimeSpan.FromDays(30));
        await PushCase.Until(() => _case.Devices()[0].EndedNotice);
        Assert.Equal("The sign-in has ended — sign in again", Assert.Single(await _case.ReceivedAsync(_browser)).GetProperty("body").GetString());

        // the session of the node has ended too
        token = await _case.Host.OpenSessionAsync(_node);
        await AskAsync(token);
        Assert.Empty(_case.Queue());

        using var again = await _case.Host.UserAsync();
        var synced = await again.PostAsJsonAsync("/api/push/devices/sync", new { endpoint = _browser.Endpoint });
        Assert.Equal(HttpStatusCode.OK, synced.StatusCode);
        Assert.Equal(["question", "queue"], _case.Devices()[0].Events);
        await AskAsync(token, "b");
        Assert.Equal("b", (await _case.ReceivedAsync(_browser))[^1].GetProperty("body").GetString());
        Assert.Equal(2, _case.Service.To(_browser).Count);
    }

    [Fact]
    public async Task A_device_that_is_not_opened_for_60_days_is_forgotten()
    {
        var (_, user) = await ReadyAsync();
        using var _ = user;

        _case.Advance(PushDelivery.DeviceLifetime);

        await PushCase.Until(() => _case.Devices().Count == 0);
    }

    [Fact]
    public async Task Marks_go_with_the_node()
    {
        var (_, user) = await ReadyAsync();
        using var _ = user;
        Assert.Single(_case.Host.WithDb(db => db.PushMarks.ToList()));

        _case.Host.WithDb(db =>
        {
            db.Nodes.Remove(db.Nodes.Single());
            return db.SaveChanges();
        });

        Assert.Empty(_case.Host.WithDb(db => db.PushMarks.ToList()));
    }
}
