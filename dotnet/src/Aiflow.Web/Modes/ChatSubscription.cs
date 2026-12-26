using System.Text.Json.Nodes;

namespace Aiflow.Server.Modes;

/// <summary>
/// The events of one session for one reader, step by step: the socket of the local panel (<see cref="LiveRoutes"/>) and
/// the socket between a node and the hub send the same messages.
/// </summary>
public static class ChatSubscription
{
    /// <summary>
    /// Sends <c>events</c> with a <c>seq</c> above <paramref name="after"/> and <c>session</c> (once and then on each
    /// change of the status) until <paramref name="ended"/>; one <c>gone</c> when there is no such session.
    /// <paramref name="sub"/> is in each message.
    /// </summary>
    public static async Task RunAsync(
        ISessionFeed? sessions, long sub, string sid, long after, Func<JsonObject, Task> send, CancellationToken ended)
    {
        if (sessions?.Tail(sid, after) is not { } tail)
        {
            await send(new JsonObject { ["type"] = "gone", ["sub"] = sub });
            return;
        }

        string? last = null;
        while (true)
        {
            // read before the events and sent after them: the holder logs a message first, so a page that learns of a
            // running turn has its message already
            var status = sessions.Status(sid);
            var events = tail.Next();
            if (events.Count > 0)
            {
                await send(new JsonObject { ["type"] = "events", ["sub"] = sub, ["events"] = new JsonArray([.. events]) });
            }

            if (status?.ToJsonString() is { } text && text != last)
            {
                await send(new JsonObject { ["type"] = "session", ["sub"] = sub, ["status"] = status });
                last = text;
            }

            await Task.Delay(LiveRoutes.Poll, ended);
        }
    }
}
