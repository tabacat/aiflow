using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Aiflow.Server.Push;
using Microsoft.AspNetCore.Hosting;

namespace Aiflow.Server.Tests.Push;

public sealed class PushApiTests : IDisposable
{
    private readonly PushCase _case = new();
    private readonly PushBrowser _browser = new();

    public void Dispose()
    {
        _browser.Dispose();
        _case.Dispose();
    }

    private static async Task<string?> ErrorOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();

    [Fact]
    public async Task A_new_device_gets_what_waits_for_the_user_of_all_projects()
    {
        using var user = await _case.Host.UserAsync();
        Assert.Equal(87, (await user.GetFromJsonAsync<JsonElement>("/api/push")).GetProperty("public_key").GetString()!.Length);

        var response = await user.PostAsJsonAsync("/api/push/devices", _browser.Subscription);

        var device = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["question", "plan", "human", "failure"], device.GetProperty("events").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(JsonValueKind.Null, device.GetProperty("projects").ValueKind);
        Assert.Equal(JsonValueKind.Null, device.GetProperty("last_error").ValueKind);
        var audit = Assert.Single(_case.Host.Audit("push.on"));
        Assert.Contains(PushBrowser.Host, audit.Details!, StringComparison.Ordinal);
        Assert.DoesNotContain("/fcm/send/", audit.Details!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Settings_are_checked_kept_and_survive_a_new_subscription_of_the_same_user()
    {
        using var user = await _case.Host.UserAsync();
        var path = "/api/push/devices/" + await PushCase.SubscribeAsync(user, _browser);

        foreach (var bad in new object[]
        {
            new { events = new[] { "question", "other" } }, new { events = "question" }, new { projects = "all" }, new { projects = new[] { 1 } },
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await user.PatchAsJsonAsync(path, bad)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await user.PatchAsJsonAsync(path, new { events = Array.Empty<string>(), projects = new[] { "n/shop" } })).StatusCode);
        await PushCase.SubscribeAsync(user, _browser);
        Assert.Empty(Assert.Single(_case.Devices()).Events);
        Assert.Equal(["n/shop"], _case.Devices()[0].Projects);

        Assert.Equal(HttpStatusCode.OK, (await user.PatchAsJsonAsync(path, new { projects = (string[]?)null })).StatusCode);
        Assert.Null(_case.Devices()[0].Projects);

        Assert.Equal(HttpStatusCode.OK, (await user.DeleteAsync(path)).StatusCode);
        Assert.Empty(_case.Devices());
        Assert.Single(_case.Host.Audit("push.off"));
    }

    [Fact]
    public async Task A_device_of_another_user_is_not_found_and_his_new_subscription_starts_again()
    {
        using var alice = await _case.Host.UserAsync();
        var id = await PushCase.SubscribeAsync(alice, _browser);
        await alice.PatchAsJsonAsync($"/api/push/devices/{id}", new { events = new[] { "queue" } });
        using var bob = await _case.Host.UserAsync("bob");

        Assert.Equal(HttpStatusCode.NotFound, (await bob.PatchAsJsonAsync($"/api/push/devices/{id}", new { events = new[] { "plan" } })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.DeleteAsync($"/api/push/devices/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsync($"/api/push/devices/{id}/test", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsJsonAsync("/api/push/devices/sync", new { endpoint = _browser.Endpoint })).StatusCode);

        // the same browser, now with his sign-in
        Assert.NotEqual(id, await PushCase.SubscribeAsync(bob, _browser));
        var device = Assert.Single(_case.Devices());
        Assert.Equal("bob", device.User);
        Assert.Equal(PushEvents.Defaults, device.Events);
    }

    [Fact]
    public async Task Above_the_limit_the_device_that_was_not_open_for_the_longest_time_goes()
    {
        using var user = await _case.Host.UserAsync();
        var first = await PushCase.SubscribeAsync(user, _browser);
        for (var i = 0; i < PushDevices.MaxPerUser; i++)
        {
            _case.Host.Time.Advance(TimeSpan.FromSeconds(1));
            using var next = new PushBrowser();
            await PushCase.SubscribeAsync(user, next);
        }

        Assert.Equal(PushDevices.MaxPerUser, _case.Devices().Count);
        Assert.DoesNotContain(_case.Devices(), d => d.Id == first);
    }

    [Fact]
    public async Task A_subscription_with_another_host_or_wrong_keys_is_refused()
    {
        using var user = await _case.Host.UserAsync();
        using var elsewhere = new PushBrowser { Endpoint = "https://push.example.com/secret-part" };

        var host = await user.PostAsJsonAsync("/api/push/devices", elsewhere.Subscription);
        Assert.Equal(HttpStatusCode.BadRequest, host.StatusCode);
        var text = await host.Content.ReadAsStringAsync();
        Assert.Contains("push_host", text, StringComparison.Ordinal);
        Assert.Contains("push.example.com", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-part", text, StringComparison.Ordinal);

        foreach (var bad in new object[]
        {
            new { endpoint = "http://fcm.googleapis.com/x", p256dh = "AA", auth = "AA" },
            new { endpoint = _browser.Endpoint, p256dh = "AA", auth = "AAAAAAAAAAAAAAAAAAAAAA" },
            new { endpoint = _browser.Endpoint, p256dh = "not base64!", auth = "" },
            new { endpoint = _browser.Endpoint },
        })
        {
            var response = await user.PostAsJsonAsync("/api/push/devices", bad);
            Assert.Equal((HttpStatusCode.BadRequest, "bad_request"), (response.StatusCode, await ErrorOf(response)));
        }

        Assert.Empty(_case.Devices());
    }

    [Fact]
    public async Task Needs_a_sign_in_the_antiforgery_header_and_the_address_of_the_server()
    {
        using var anonymous = _case.Host.HttpsClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/push")).StatusCode);
        using var bare = await _case.Host.UserAsync(antiforgery: false);
        Assert.Equal(HttpStatusCode.BadRequest, (await bare.PostAsJsonAsync("/api/push/devices", _browser.Subscription)).StatusCode);
        Assert.Empty(_case.Devices());

        using var without = new PushCase(publicOrigin: null);
        using var user = await without.Host.UserAsync();
        var response = await user.GetAsync("/api/push");
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "not_configured"), (response.StatusCode, await ErrorOf(response)));
    }

    [Fact]
    public async Task The_test_notification_has_a_button_and_changes_quietly_unless_it_was_removed()
    {
        using var user = await _case.Host.UserAsync();
        var path = $"/api/push/devices/{await PushCase.SubscribeAsync(user, _browser)}/test";

        Assert.Equal(HttpStatusCode.OK, (await user.PostAsync(path, null)).StatusCode);

        var shown = _browser.Read(Assert.Single(_case.Service.To(_browser)).Body);
        Assert.Equal("Check the button", shown.GetProperty("actions")[0].GetProperty("title").GetString());
        _case.Advance(PushEndpoints.TestTime);
        var messages = await _case.ReceivedAsync(_browser);
        Assert.Equal(2, messages.Count);
        Assert.Equal(
            (shown.GetProperty("tag").GetString(), "The test is over", true),
            (messages[1].GetProperty("tag").GetString(), messages[1].GetProperty("body").GetString(), messages[1].GetProperty("quiet").GetBoolean()));

        await user.PostAsync(path, null);
        await user.PostAsync(path, null);
        Assert.Single(_case.Queue()); // one change for both
        await user.PostAsJsonAsync("/api/push/devices/gone", new { endpoint = _browser.Endpoint, tag = shown.GetProperty("tag").GetString() });
        Assert.Empty(_case.Queue());
    }

    [Fact]
    public async Task A_test_that_fails_says_why()
    {
        using var user = await _case.Host.UserAsync();
        var path = $"/api/push/devices/{await PushCase.SubscribeAsync(user, _browser)}/test";
        _case.Service.Status(HttpStatusCode.Forbidden);

        var response = await user.PostAsync(path, null);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("push_failed", text, StringComparison.Ordinal);
        Assert.Contains($"{PushBrowser.Host}: HTTP 403", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/fcm/send/", text, StringComparison.Ordinal);
        Assert.Empty(_case.Queue());
        Assert.Empty(_case.Host.WithDb(db => db.PushShown.ToList()));
    }

    [Fact]
    public async Task Logout_removes_the_devices_of_this_sign_in_only()
    {
        using var phone = await _case.Host.UserAsync();
        await PushCase.SubscribeAsync(phone, _browser);
        _case.Host.Time.Advance(TimeSpan.FromMinutes(1));
        using var laptop = await _case.Host.UserAsync();
        using var other = new PushBrowser();
        await PushCase.SubscribeAsync(laptop, other);

        Assert.True((await phone.PostAsync("/api/logout", null)).IsSuccessStatusCode);

        Assert.Equal(other.Endpoint, Assert.Single(_case.Devices()).Endpoint);
    }

    [Fact]
    public async Task Worker_is_served_to_everyone_in_the_language_of_the_server()
    {
        using var russian = new PushCase("ru");
        foreach (var (one, text) in new[] { (_case, "The button works"), (russian, "Кнопка работает") })
        {
            using var anonymous = one.Host.HttpsClient();
            var response = await anonymous.GetAsync("/sw.js");
            var script = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/javascript", response.Content.Headers.ContentType!.MediaType);
            Assert.True(response.Headers.CacheControl!.NoCache);
            Assert.Contains(text, script, StringComparison.Ordinal);
            Assert.Contains("addEventListener(\"push\"", script, StringComparison.Ordinal);
            // the page always comes from the server
            Assert.DoesNotContain("addEventListener(\"fetch\"", script, StringComparison.Ordinal);
            Assert.DoesNotContain("__", script, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Start_fails_on_a_push_host_that_is_not_a_name()
    {
        var error = Assert.ThrowsAny<Exception>(
            () => new Nodes.NodeTestHost(configure: b => b.UseSetting("Aiflow:PushHosts", "https://push.example.com")));

        Assert.Contains("Aiflow:PushHosts", error.ToString(), StringComparison.Ordinal);
    }
}
