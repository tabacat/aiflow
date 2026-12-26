using System.Buffers.Text;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Chats;
using Aiflow.Server.Modes;
using Aiflow.Server.Nodes;
using Aiflow.Service.Actions;

namespace Aiflow.Service.Node;

/// <summary>
/// The chats of this machine for the pages of the server (thread <c>node-chats</c>). The node opens one WebSocket to
/// <c>GET /node/v2/live</c> and answers what the server asks there: the history of a session and its new events. It gives
/// only a session of a project that is open to the server (<see cref="SessionAccess"/>), cleaned as the snapshot is, and
/// nothing while <c>remote_chats</c> is off. Every message is sealed (<see cref="SocketSeal"/>). A lost socket is opened again after 1, 2, 5, then every 30 s; the
/// server then asks again for the events after the last one that it has.
/// </summary>
internal sealed class NodeChats(NodeClient client, Func<IEnumerable<KeyValuePair<string, Store>>> stores, ISessionFeed sessions, Action<string> log)
{
    /// <summary>The key of <c>status.json</c>: <c>{state, error?}</c>, see the constants below.</summary>
    public const string StatusKey = "chats";

    public const string Live = "live";

    public const string Connecting = "connecting";

    /// <summary>The server got a request without an upgrade: a proxy before it drops the headers.</summary>
    public const string Proxy = "proxy";

    /// <summary>The server has no such address yet.</summary>
    public const string OldServer = "old_server";

    public const string Failed = "error";

    /// <summary>The state while <c>remote_chats</c> is off; it is computed, not stored.</summary>
    public const string Off = "off";

    // how often the loop looks at the switch, the join and the ident when nothing wakes it
    private static readonly TimeSpan Look = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan ConnectWait = TimeSpan.FromSeconds(30);

    // a socket that lived this long was a good one: the next one is tried after a second again
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(30);

    private readonly Func<IEnumerable<KeyValuePair<string, Store>>> _stores = stores;
    private readonly ISessionFeed _sessions = sessions;

    // a history can be large: two pages at a time are enough
    private readonly SemaphoreSlim _histories = new(2);
    private readonly SemaphoreSlim _wake = new(0);
    private string? _state;

    /// <summary>The switch may have changed: the loop looks now, and forgets its pause.</summary>
    public void Wake() => _wake.Release();

    /// <summary>Runs until <paramref name="stopping"/>; it never throws.</summary>
    public async Task RunAsync(CancellationToken stopping)
    {
        var attempt = 0;
        var retryAt = 0L;
        NodeClient.Ident? last = null;
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                var on = GlobalSettings.Read().RemoteChats;
                var ident = on ? client.Ready() : null;
                if (ident is not null && ident != last)
                {
                    (last, attempt, retryAt) = (ident, 0, 0);
                }

                if (ident is null || Environment.TickCount64 < retryAt)
                {
                    if (await _wake.WaitAsync(Look, stopping))
                    {
                        (attempt, retryAt) = (0, 0);
                    }

                    continue;
                }

                var started = Environment.TickCount64;
                var state = await ConnectAsync(ident, stopping);
                attempt = Environment.TickCount64 - started >= Settled.TotalMilliseconds ? 0 : attempt;
                retryAt = Environment.TickCount64 + (long)NodeFiles.ChatRetry(attempt++, state == OldServer).TotalMilliseconds;
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (NodeClient.BlockedException)
            {
                // the node is revoked or unknown to the server: Ready says no until that changes
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Report(Failed, e.Message);
                retryAt = Environment.TickCount64 + (long)NodeFiles.ChatRetry(attempt++, slow: false).TotalMilliseconds;
            }
        }
    }

    // one socket from its request to its end; → why there is none now
    private async Task<string> ConnectAsync(NodeClient.Ident ident, CancellationToken stopping)
    {
        if (_state != Live)
        {
            Report(Connecting);
        }

        const string Path = NodeProtocol.PathPrefix + "/live";
        NodeClient.Session? stale = null;
        while (true)
        {
            var session = client.GetSession(ident, stale);
            var id = NodeKey.NewSecret();
            using var raw = new ClientWebSocket();
            raw.Options.CollectHttpResponseDetails = true;
            raw.Options.KeepAliveInterval = JsonSocket.Ping;
            raw.Options.KeepAliveTimeout = JsonSocket.Ping;
            raw.Options.SetRequestHeader(SealedRequests.SessionHeader, session.Id);
            raw.Options.SetRequestHeader(SealedRequests.RequestHeader, id);
            raw.Options.SetRequestHeader(SealedRequests.SealHeader,
                Base64Url.EncodeToString(session.Keys.SealRequest("GET", Path, session.Id, id, [])));
            raw.Options.SetRequestHeader(NodeProtocol.VersionHeader, NodeHttp.Protocol);
            raw.Options.SetRequestHeader("User-Agent", $"aiflow/{BuildInfo.Current}");
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                limit.CancelAfter(ConnectWait);
                // http → ws, https → wss
                await raw.ConnectAsync(new Uri("ws" + ident.Origin["http".Length..] + Path), NodeHttp.Client(), limit.Token);
            }
            catch (Exception e) when (e is WebSocketException or HttpRequestException or OperationCanceledException && !stopping.IsCancellationRequested)
            {
                switch (raw.HttpStatusCode)
                {
                    case HttpStatusCode.Unauthorized when stale is null:
                        stale = session; // the server was started again and does not know the session
                        continue;
                    case HttpStatusCode.BadRequest:
                        return Report(Proxy);
                    case HttpStatusCode.NotFound:
                        return Report(OldServer);
                    default:
                        return Report(Failed, e is OperationCanceledException ? "timed out" : e.Message);
                }
            }

            Report(Live);
            await ServeAsync(raw, ident, session.Keys.Socket(session.Id, id, server: false), stopping);
            return Report(Connecting);
        }
    }

    private async Task ServeAsync(ClientWebSocket raw, NodeClient.Ident ident, SocketSeal seal, CancellationToken stopping)
    {
        using var socket = new JsonSocket(raw, ChatLimits.MaxPageMessage, seal: seal);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var work = new Work(this, socket, ended.Token);
        var run = socket.RunAsync(work.HandleAsync, stopping);
        try
        {
            while (!socket.Ended.IsCompleted)
            {
                if (!GlobalSettings.Read().RemoteChats)
                {
                    // the server ends the open chats at this message, and nothing goes out after it
                    await ended.CancelAsync();
                    await socket.SendAsync(new JsonObject { ["type"] = "off" }, stopping);
                    break;
                }

                if (client.Ready() != ident)
                {
                    break; // the node left the server, or joined another one
                }

                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                await Task.WhenAny(socket.Ended, _wake.WaitAsync(Look, idle.Token));
                await idle.CancelAsync();
            }
        }
        finally
        {
            socket.End();
            await ended.CancelAsync();
            await run;
            await work.EndAsync();
        }
    }

    private string Report(string state, string? error = null)
    {
        var line = state + (error is null ? string.Empty : ": " + error);
        if (line == _state)
        {
            return state;
        }

        _state = line;
        try
        {
            NodeFiles.SaveStatus(new JsonObject { [StatusKey] = new JsonObject { ["state"] = state, ["error"] = error } });
            if (state is not (Connecting or Live))
            {
                log($"node: chats: {line}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the status file and the log are reports: the chats go on without them
        }

        return state;
    }

    // what the server asked for over one socket
    private sealed class Work(NodeChats owner, JsonSocket socket, CancellationToken ended)
    {
        // only the receiving loop touches these, and EndAsync after it
        private readonly Dictionary<long, CancellationTokenSource> _chats = [];
        private readonly List<Task> _tasks = [];

        // a message that this node does not know is of a newer server: nothing happens
        public Task HandleAsync(JsonObject message, int size)
        {
            var project = JsonRead.AsString(message["project"]) ?? string.Empty;
            var sid = JsonRead.AsString(message["sid"]) ?? string.Empty;
            switch (JsonRead.AsString(message["type"]))
            {
                case "history" when JsonRead.Int(message["id"]) is { } id:
                    Start(() => HistoryAsync(id, project, sid));
                    break;
                case "chat" when JsonRead.Int(message["sub"]) is { } sub:
                    EndChat(sub);
                    var chat = _chats[sub] = CancellationTokenSource.CreateLinkedTokenSource(ended);
                    var after = JsonRead.Int(message["after"]) ?? 0;
                    var token = chat.Token;
                    Start(() => ChatAsync(sub, project, sid, after, token));
                    break;
                case "chat_end" when JsonRead.Int(message["sub"]) is { } sub:
                    EndChat(sub);
                    break;
            }

            return Task.CompletedTask;
        }

        public async Task EndAsync()
        {
            await Task.WhenAll(_tasks);
            foreach (var chat in _chats.Values)
            {
                chat.Dispose();
            }
        }

        // work that fails ends the socket: the server asks again over the next one
        private void Start(Func<Task> work)
        {
            _tasks.RemoveAll(t => t.IsCompleted);
            _tasks.Add(Task.Run(async () =>
            {
                try
                {
                    await work();
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    socket.End();
                }
            }, CancellationToken.None));
        }

        private void EndChat(long sub)
        {
            if (_chats.Remove(sub, out var chat))
            {
                chat.Cancel();
                chat.Dispose();
            }
        }

        private bool Allowed(string project, string sid) => SessionAccess.Find(owner._stores(), project, sid) is not null;

        private ChatParts Parts() => new(owner._stores().Select(s => s.Value.Root));

        private async Task HistoryAsync(long id, string project, string sid)
        {
            await owner._histories.WaitAsync(ended);
            try
            {
                if (!Allowed(project, sid) || owner._sessions.Status(sid) is not { } status
                    || owner._sessions.Events(sid, 0) is not { } events)
                {
                    await socket.SendAsync(new JsonObject { ["type"] = "gone", ["id"] = id }, ended);
                    return;
                }

                var parts = Parts();
                var first = parts.Clean(status);
                long sent = 0;
                foreach (var (part, last) in parts.Split(events))
                {
                    var message = new JsonObject { ["type"] = "history", ["id"] = id, ["events"] = part, ["last"] = last };
                    if (first is not null)
                    {
                        message["status"] = first;
                        first = null;
                    }

                    sent += await SendAsync(message, ended);
                    if (sent > ChatLimits.MaxHistory)
                    {
                        return; // the server counts the same bytes and has given up
                    }
                }
            }
            finally
            {
                owner._histories.Release();
            }
        }

        private Task ChatAsync(long sub, string project, string sid, long after, CancellationToken chat)
        {
            if (!Allowed(project, sid))
            {
                return socket.SendAsync(new JsonObject { ["type"] = "gone", ["sub"] = sub }, chat);
            }

            var parts = Parts();
            return ChatSubscription.RunAsync(owner._sessions, sub, sid, after, async message =>
            {
                // the user can close the project to the server while a chat is open
                if (!Allowed(project, sid))
                {
                    await socket.SendAsync(new JsonObject { ["type"] = "gone", ["sub"] = sub }, chat);
                    throw new OperationCanceledException();
                }

                if (message["events"] is JsonArray events)
                {
                    foreach (var (part, _) in parts.Split([.. events.OfType<JsonObject>()]))
                    {
                        await SendAsync(new JsonObject { ["type"] = "events", ["sub"] = sub, ["events"] = part }, chat);
                    }

                    return;
                }

                if (message["status"] is { } status)
                {
                    message["status"] = parts.Clean(status);
                }

                await SendAsync(message, chat);
            }, chat);
        }

        private async Task<long> SendAsync(JsonObject message, CancellationToken stop)
        {
            var bytes = JsonSocket.Bytes(message);
            await socket.SendAsync(bytes, stop);
            return bytes.Length;
        }
    }
}
