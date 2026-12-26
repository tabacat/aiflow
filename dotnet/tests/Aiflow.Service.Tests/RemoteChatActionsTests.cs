using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Modes;
using Aiflow.Tools.Sessions;

namespace Aiflow.Service.Tests;

/// <summary>
/// The chat actions of a user of the server: only for the sessions of the named project, only while chats through the
/// server are on, and never with a terminal, a window or a file.
/// </summary>
public sealed class RemoteChatActionsTests : PanelCase
{
    private const string Bob = "remote:bob";
    private const string Sid = "opencode-0000abcd";

    private static readonly string[] Opens = [ActionRegistry.OpenSession, ActionRegistry.OpenReviewer, ActionRegistry.OpenOrchestrator];

    private readonly List<JsonObject> _channel = [];

    public RemoteChatActionsTests()
    {
        Seams = Seams with
        {
            Hosted = new HostedSeams
            {
                Alive = _ => true,
                Aiflow = () => ["aiflow"],
                Holder = _ => ("holder", null),
                Spawn = (_, _, _) => null,
                Run = (cmd, _, _, _) => new ProcessResult([.. cmd], 0, "1.2.3", string.Empty),
                Channel = (_, command) =>
                {
                    _channel.Add(command);
                    return new JsonObject { ["ok"] = true };
                },
            },
        };
    }

    private static IEnumerable<string> ChatActions => ActionRegistry.All.Select(a => a.Name).Where(n => n.StartsWith("session_", StringComparison.Ordinal));

    private static void Session(string sid, string? root, string tool = "opencode") => HostedSessions.Write(new JsonObject
    {
        ["sid"] = sid,
        ["tool"] = tool,
        ["runner"] = HolderCli.Runner,
        ["format"] = HolderEvents.Format,
        ["root"] = root,
        ["cwd"] = root,
        ["status"] = "idle",
        ["holder"] = new JsonObject { ["pid"] = 4242, ["channel"] = "x", ["token"] = "t" },
    });

    // a value that is good for every session_* action
    private static JsonObject Value(string sid) => new()
    {
        ["sid"] = sid,
        ["text"] = "go on",
        ["id"] = "m1",
        ["ask_id"] = "per_1",
        ["reply"] = "once",
        ["tokens"] = 150_000,
        ["turn"] = 1,
        ["model"] = "openai/gpt-5",
        ["effort"] = "",
    };

    private (int Status, JsonObject Body) Chat(string action, JsonObject value) => Run(action, new JsonObject { ["value"] = value }, Bob);

    private void Worker(string id, string sid) => Add(id, new JsonObject
    {
        ["state"] = "in_progress",
        ["sessions"] = new JsonObject { ["worker"] = new JsonArray(new JsonObject { ["id"] = sid, ["session_id"] = "ses_1", ["tool"] = "opencode" }) },
    });

    [Fact]
    public void No_action_touches_a_session_of_another_project()
    {
        Session("opencode-00000001", Path.Combine(Project.Tmp, "other"));
        Session("opencode-00000002", Home);
        Session("opencode-00000003", null);

        foreach (var action in ChatActions)
        {
            foreach (var sid in new[] { "opencode-00000001", "opencode-00000002", "opencode-00000003", "opencode-ffffffff" })
            {
                var before = HostedSessions.Read(sid)?.ToJsonString();
                Assert.Equal((action, 404), (action, Chat(action, Value(sid)).Status));
                Assert.Equal(before, HostedSessions.Read(sid)?.ToJsonString());
            }
        }

        Assert.Empty(_channel);
        Session(Sid, Root);
        Assert.Equal(200, Chat("session_send", Value(Sid)).Status);
        Assert.Equal("go on", JsonRead.Str(Assert.Single(_channel)["text"]));
    }

    [Fact]
    public void Switched_off_or_closed_to_the_server_everything_is_refused_before_anything_starts()
    {
        Session(Sid, Root);
        Worker("a", Sid);
        Assert.Null(GlobalSettings.Set(GlobalSettings.RemoteChatsKey, false));
        foreach (var action in ChatActions.Concat(Opens))
        {
            var (status, body) = Run(action, new JsonObject { ["id"] = "a", ["value"] = Value(Sid) }, Bob);
            Assert.Equal((action, 403, "chats_off"), (action, status, JsonRead.AsString(body["error"])));
        }

        // the switch is about the server: the panel of this machine goes on
        Assert.Equal(200, Run("session_send", new JsonObject { ["value"] = Value(Sid) }).Status);
        _channel.Clear();

        Assert.Null(GlobalSettings.Set(GlobalSettings.RemoteChatsKey, true));
        Store.SetConfig("remote", false);
        foreach (var action in ChatActions.Concat(Opens))
        {
            Assert.Equal((action, 404), (action, Run(action, new JsonObject { ["id"] = "a", ["value"] = Value(Sid) }, Bob).Status));
        }

        Assert.Empty(_channel);
        Assert.Empty(Claude.Sessions);
        Assert.Empty(Claude.Launched);
    }

    [Fact]
    public void Open_session_takes_the_sid_of_the_value_and_only_one_of_the_task()
    {
        const string other = "opencode-00000005";
        Session(Sid, Root);
        Session(other, Root);
        Worker("a", Sid);
        Worker("b", other);
        var t = Store.Task("a")!;
        t["sessions"]!["worker"]!.AsArray().Add(new JsonObject { ["id"] = "opencode-00000006", ["session_id"] = "ses_2", ["tool"] = "opencode" });
        Store.SaveTask(t);
        Session("opencode-00000006", Root);
        (int Status, JsonObject Body) Open(JsonObject? value) =>
            Run("open_session", new JsonObject { ["id"] = "a", ["value"] = value, ["sid"] = other, ["target"] = "external" }, Bob);

        foreach (var (value, sid) in new[] { (new JsonObject { ["sid"] = Sid }, Sid), (null, "opencode-00000006") })
        {
            var (status, body) = Open(value);
            Assert.Equal((200, "chat", sid, "worker"),
                (status, JsonRead.AsString(body["kind"]), JsonRead.AsString(body["sid"]), JsonRead.AsString(body["role"])));
        }

        Assert.Equal(400, Open(new JsonObject { ["sid"] = other }).Status);
        Assert.Empty(Launched);
    }

    [Fact]
    public void A_session_that_needs_a_terminal_is_refused_with_the_name_of_the_local_panel()
    {
        Add("a", new JsonObject
        {
            ["state"] = "in_review",
            ["sessions"] = new JsonObject { ["worker"] = new JsonArray(new JsonObject { ["id"] = "w1", ["session_id"] = "uuid-w1" }) },
        });

        var (status, body) = Run("open_session", new JsonObject { ["id"] = "a" }, Bob);

        Assert.NotEqual(200, status);
        Assert.Contains("локальной панели", JsonRead.Str(body["error"]), StringComparison.Ordinal);
        Assert.Empty(Launched);
    }

    [Fact]
    public void Fresh_starts_a_new_coordinator_and_without_it_the_same_one_opens()
    {
        Claude.Added = sid => Session(sid, Root, "claude");
        (int Status, JsonObject Body) Open(JsonObject? value) => Run("open_orchestrator", new JsonObject { ["value"] = value }, Bob);

        var first = Open(null);
        Assert.Equal((200, "chat", true), (first.Status, JsonRead.AsString(first.Body["kind"]), (bool)first.Body["started"]!));
        var sid = JsonRead.Str(first.Body["sid"]);
        Claude.FinishTurn(sid);
        Assert.Equal(sid, JsonRead.Str(Open(null).Body["sid"]));

        var next = Open(new JsonObject { ["fresh"] = true });
        Assert.Equal((200, true), (next.Status, (bool)next.Body["started"]!));
        Assert.NotEqual(sid, JsonRead.Str(next.Body["sid"]));
        Assert.Empty(Launched);
    }

    [Fact]
    public void Files_are_refused_and_a_message_that_is_taken_back_stays_out_of_the_answer()
    {
        Session(Sid, Root);
        HostedSessions.Update(Sid, r =>
        {
            r["holder"] = null;
            r["pending"] = new JsonArray(new JsonObject { ["id"] = "m1", ["text"] = "a secret", ["source"] = "panel" });
        });

        var (status, body) = Chat("session_unsend", new JsonObject { ["sid"] = Sid, ["id"] = "m1" });
        Assert.Equal((200, true, false), (status, body.ContainsKey("sid"), body.ToJsonString().Contains("secret", StringComparison.Ordinal)));

        var value = Value(Sid);
        value["files"] = new JsonArray(new JsonObject { ["name"] = "a.png", ["data"] = "AAAA" });
        Assert.Equal(400, Chat("session_send", value).Status);
        Assert.Empty(_channel);
        Assert.Empty(HolderStart.Pending(HostedSessions.Read(Sid)!));
    }
}
