using System.Net;
using System.Text;
using System.Text.Json;
using Aiflow.Server.Nodes;
using Aiflow.Server.Tests.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Aiflow.Server.Tests.Chats;

/// <summary>The chat actions as commands: what reaches the node, and what the hub keeps of them.</summary>
public sealed class ChatCommandTests : ChatCase
{
    private const string Secret = "please rename the cart";

    private async Task<string> QueueAsync(string action, object value)
    {
        var reply = await NodeTestHost.ActionAsync(User, new { project = Project, action, value });
        Assert.Equal(HttpStatusCode.Accepted, reply.Status);
        return reply.Json.GetProperty("command").GetString()!;
    }

    // everything that the hub has on disk about the commands
    private string Stored() => Host.WithDb(db => string.Join(
        '\n',
        db.Commands.AsEnumerable().Select(c => c.Payload + c.Result).Concat(db.Audit.AsEnumerable().Select(a => a.Details))));

    private async Task<JsonElement> DeliveredAsync()
    {
        var poll = await Host.PollAsync(Token);
        Assert.Equal(HttpStatusCode.OK, poll.Status);
        ProtocolSchemas.AssertValid("commands.response", poll.Body);
        return Assert.Single(poll.Json.GetProperty("commands").EnumerateArray());
    }

    [Theory]
    [InlineData("session_send", true)]
    [InlineData("session_edit", false)]
    [InlineData("session_answer", true)]
    [InlineData("session_unsend", true)]
    public async Task The_text_of_a_chat_is_erased_when_the_command_is_final(string action, bool ok)
    {
        var id = await QueueAsync(action, new { sid = Sid, text = Secret });
        Assert.Equal(Secret, (await DeliveredAsync()).GetProperty("value").GetProperty("text").GetString());

        await Host.PostResultAsync(Token, id, ok ? new { ok = true, data = new { sid = Sid } } : new { ok = false, error = "busy" });

        Assert.DoesNotContain(Secret, Stored(), StringComparison.Ordinal);
        var command = await NodeTestHost.UserGetAsync(User, "/api/commands/" + id);
        Assert.Equal(ok ? "done" : "failed", command.Json.GetProperty("status").GetString());
    }

    [Fact]
    public async Task The_text_of_a_message_that_expired_is_erased()
    {
        await QueueAsync("session_send", new { sid = Sid, text = Secret });
        await QueueAsync("amend", "make it blue");
        Assert.Contains(Secret, Stored(), StringComparison.Ordinal);

        Host.Time.Advance(TimeSpan.FromMinutes(11));
        await Host.App.Services.GetRequiredService<NodeCleanupService>().RunOnceAsync();

        Assert.DoesNotContain(Secret, Stored(), StringComparison.Ordinal);
        Assert.Contains("make it blue", Stored(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chat_commands_are_deleted_after_a_quarter_of_an_hour_and_the_others_stay()
    {
        await QueueAsync("session_interrupt", new { sid = Sid });
        await QueueAsync("amend", "make it blue");
        var cleanup = Host.App.Services.GetRequiredService<NodeCleanupService>();

        Host.Time.Advance(TimeSpan.FromMinutes(14));
        await cleanup.RunOnceAsync();
        Assert.Equal(2, Host.WithDb(db => db.Commands.Count()));

        Host.Time.Advance(TimeSpan.FromMinutes(1));
        await cleanup.RunOnceAsync();
        Assert.Equal("amend", Assert.Single(Host.WithDb(db => db.Commands.ToList())).Action);
    }

    [Fact]
    public async Task Sid_and_fresh_of_an_opening_go_to_the_node_in_the_value_and_nothing_else_does()
    {
        await NodeTestHost.ActionAsync(User, new
        {
            project = Project,
            action = "open_session",
            id = "fix-cart",
            sid = Sid,
            target = "external",
            value = new { cwd = "/" },
        });
        var open = await DeliveredAsync();
        Assert.Equal("fix-cart", open.GetProperty("task").GetString());
        Assert.Equal($$"""{"sid":"{{Sid}}"}""", open.GetProperty("value").GetRawText());

        await NodeTestHost.ActionAsync(User, new { project = Project, action = "open_orchestrator", fresh = true, target = "panel" });
        Assert.Equal("""{"fresh":true}""", (await DeliveredAsync()).GetProperty("value").GetRawText());
    }

    [Fact]
    public async Task The_shared_coordinator_is_refused()
    {
        var reply = await NodeTestHost.ActionAsync(User, new { project = Project, action = "open_orchestrator", home = true });

        Assert.Equal((HttpStatusCode.BadRequest, "local_only"), (reply.Status, reply.Error));
        Assert.Equal(0, Host.WithDb(db => db.Commands.Count()));
    }

    [Fact]
    public async Task A_message_of_a_hundred_thousand_characters_fits()
    {
        var text = new string('ы', 100_000);

        // a browser sends the letters as they are, not as \u escapes
        using var body = new StringContent($$"""{"project":"{{Project}}","action":"session_send","value":{"sid":"{{Sid}}","text":"{{text}}"} }""",
            Encoding.UTF8, "application/json");
        using var reply = await User.PostAsync("/api/action", body);

        Assert.Equal(HttpStatusCode.Accepted, reply.StatusCode);
        Assert.Equal(text, (await DeliveredAsync()).GetProperty("value").GetProperty("text").GetString());
    }
}
