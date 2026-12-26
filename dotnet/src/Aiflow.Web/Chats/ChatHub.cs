using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.Server.Chats;

/// <summary>How a request for a history ended.</summary>
public enum HistoryOutcome
{
    Ok,

    /// <summary>The node has no such session in this project.</summary>
    Unknown,

    /// <summary>The node has no socket, or lost it meanwhile.</summary>
    Offline,

    /// <summary>Chats through the server are off on the node.</summary>
    Off,

    TooLarge,

    TimedOut,
}

/// <summary>
/// The chats between the pages and the nodes, in memory only: which node has a socket, which page follows which session,
/// which histories are on their way. No text of a chat is stored or logged. The hub gives every subscription a number of
/// its own, so two pages, and two nodes with the same session id, never mix.
/// </summary>
public sealed class ChatHub(ChatLimits limits)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, NodeLink> _links = new(StringComparer.Ordinal);
    private readonly Dictionary<long, Subscription> _subs = [];
    private readonly HashSet<PageLink> _pages = [];
    private long _next;

    /// <summary>The socket of one node.</summary>
    public sealed class NodeLink(string nodeId, JsonSocket socket)
    {
        public string NodeId => nodeId;

        internal JsonSocket Socket => socket;

        internal Dictionary<long, History> Histories { get; } = [];
    }

    /// <summary>The socket of one page; <paramref name="signIn"/> names the sign-in that it belongs to.</summary>
    public sealed class PageLink(string signIn, JsonSocket socket)
    {
        internal string SignIn => signIn;

        internal JsonSocket Socket => socket;

        /// <summary>The subscriptions of the page, by its own number.</summary>
        internal Dictionary<long, Subscription> Subs { get; } = [];
    }

    internal sealed class Subscription(long id, PageLink page, long pageSub, string nodeId, string project, string sid, long after)
    {
        public long Id => id;

        public PageLink Page => page;

        public long PageSub => pageSub;

        public string NodeId => nodeId;

        /// <summary>The last event that went to the page: a new socket of the node goes on after it.</summary>
        public long After { get; set; } = after;

        public JsonObject Request() =>
            new() { ["type"] = "chat", ["sub"] = id, ["project"] = project, ["sid"] = sid, ["after"] = After };

        public void Tell(string type, string? reason = null)
        {
            var message = new JsonObject { ["type"] = type, ["sub"] = pageSub };
            if (reason is not null)
            {
                message["reason"] = reason;
            }

            page.Socket.Post(message);
        }
    }

    internal sealed class History(CancellationTokenSource timer)
    {
        public CancellationTokenSource Timer => timer;

        public TaskCompletionSource<HistoryOutcome> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public JsonNode? Status { get; set; }

        public JsonArray Events { get; } = [];

        public long Size { get; set; }
    }

    /// <summary>The node has a socket now.</summary>
    public bool IsLive(string nodeId)
    {
        lock (_lock)
        {
            return _links.ContainsKey(nodeId);
        }
    }

    // ---------- nodes ----------

    /// <summary>The node has connected: its socket replaces an earlier one, and the open chats go on through it.</summary>
    public NodeLink Attach(string nodeId, JsonSocket socket)
    {
        lock (_lock)
        {
            if (_links.Remove(nodeId, out var old))
            {
                Drop(old, HistoryOutcome.Offline);
            }

            var link = _links[nodeId] = new NodeLink(nodeId, socket);
            foreach (var sub in SubsOf(nodeId))
            {
                socket.Post(sub.Request());
            }

            return link;
        }
    }

    /// <summary>The socket has ended. Its chats wait for the next one, unless a new socket has replaced it already.</summary>
    public void Detach(NodeLink link)
    {
        lock (_lock)
        {
            if (_links.GetValueOrDefault(link.NodeId) != link)
            {
                return;
            }

            _links.Remove(link.NodeId);
            Drop(link, HistoryOutcome.Offline);
            foreach (var sub in SubsOf(link.NodeId))
            {
                sub.Tell("offline");
            }
        }
    }

    /// <summary>The node is revoked: its socket closes, and its chats are over.</summary>
    public void Revoke(string nodeId) => EndNode(nodeId, "revoked", HistoryOutcome.Offline);

    /// <summary>A message of the node, <paramref name="size"/> bytes long. One of a replaced socket is ignored, an unknown one too.</summary>
    public void Receive(NodeLink link, JsonObject message, int size)
    {
        lock (_lock)
        {
            if (_links.GetValueOrDefault(link.NodeId) != link)
            {
                return;
            }

            var sub = JsonRead.Int(message["sub"]) is { } number && _subs.GetValueOrDefault(number) is { } known && known.NodeId == link.NodeId
                ? known
                : null;
            var history = JsonRead.Int(message["id"]) is { } id ? link.Histories.GetValueOrDefault(id) : null;
            switch (JsonRead.AsString(message["type"]))
            {
                case "events" when sub is not null && message["events"] is JsonArray { Count: > 0 } events:
                    message.Remove("events");
                    sub.After = Math.Max(sub.After, JsonRead.Int(events[^1]?["seq"]) ?? 0);
                    sub.Page.Socket.Post(new JsonObject { ["type"] = "events", ["sub"] = sub.PageSub, ["events"] = events });
                    break;
                case "session" when sub is not null:
                    var status = message["status"];
                    message.Remove("status");
                    sub.Page.Socket.Post(new JsonObject { ["type"] = "session", ["sub"] = sub.PageSub, ["status"] = status });
                    break;
                case "gone" when sub is not null:
                    sub.Tell("gone");
                    Remove(sub);
                    break;
                case "gone" when history is not null:
                    history.Done.TrySetResult(HistoryOutcome.Unknown);
                    break;
                case "history" when history is not null:
                    Add(history, message, size);
                    break;
                case "off":
                    EndNode(link.NodeId, "off", HistoryOutcome.Off);
                    break;
            }
        }
    }

    // ---------- pages ----------

    public PageLink AddPage(string signIn, JsonSocket socket)
    {
        var page = new PageLink(signIn, socket);
        lock (_lock)
        {
            _pages.Add(page);
        }

        return page;
    }

    public void RemovePage(PageLink page)
    {
        lock (_lock)
        {
            _pages.Remove(page);
            foreach (var sub in page.Subs.Values.ToList())
            {
                Cancel(sub);
            }
        }
    }

    /// <summary>The user signed out: the sockets of this sign-in close.</summary>
    public void EndSignIn(string signIn)
    {
        lock (_lock)
        {
            foreach (var page in _pages.Where(p => p.SignIn == signIn))
            {
                page.Socket.End();
            }
        }
    }

    /// <summary>
    /// The page follows a session after the event <paramref name="after"/>. The same number again replaces the earlier
    /// subscription. <paramref name="off"/>: the last snapshot of the node says that it gives no chats.
    /// </summary>
    public void Subscribe(PageLink page, long pageSub, string nodeId, string project, string sid, long after, bool off)
    {
        lock (_lock)
        {
            Unsubscribe(page, pageSub);
            var sub = new Subscription(++_next, page, pageSub, nodeId, project, sid, after);
            var link = _links.GetValueOrDefault(nodeId);
            if (page.Subs.Count >= limits.MaxChats)
            {
                sub.Tell("closed", "limit");
                return;
            }

            if (link is null && off)
            {
                sub.Tell("closed", "off");
                return;
            }

            _subs[sub.Id] = page.Subs[pageSub] = sub;
            if (link is null)
            {
                sub.Tell("offline");
            }
            else
            {
                link.Socket.Post(sub.Request());
            }
        }
    }

    public void Unsubscribe(PageLink page, long pageSub)
    {
        lock (_lock)
        {
            if (page.Subs.GetValueOrDefault(pageSub) is { } sub)
            {
                Cancel(sub);
            }
        }
    }

    /// <summary>The whole history of a session, asked from its node. Events and status are set only with <see cref="HistoryOutcome.Ok"/>.</summary>
    public async Task<(HistoryOutcome Outcome, JsonNode? Status, JsonArray Events)> HistoryAsync(
        string nodeId, string project, string sid, CancellationToken ct)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var history = new History(timer);
        long id;
        NodeLink? link;
        lock (_lock)
        {
            if (!_links.TryGetValue(nodeId, out link))
            {
                return (HistoryOutcome.Offline, null, []);
            }

            id = ++_next;
            link.Histories[id] = history;
            timer.CancelAfter(limits.HistoryWait);
            link.Socket.Post(new JsonObject { ["type"] = "history", ["id"] = id, ["project"] = project, ["sid"] = sid });
        }

        try
        {
            var outcome = await history.Done.Task.WaitAsync(timer.Token);
            return outcome == HistoryOutcome.Ok ? (outcome, history.Status, history.Events) : (outcome, null, []);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (HistoryOutcome.TimedOut, null, []);
        }
        finally
        {
            lock (_lock)
            {
                link.Histories.Remove(id);
            }
        }
    }

    private void Add(History history, JsonObject part, int size)
    {
        history.Size += size;
        if (history.Size > ChatLimits.MaxHistory)
        {
            history.Done.TrySetResult(HistoryOutcome.TooLarge);
            return;
        }

        history.Timer.CancelAfter(limits.HistoryWait);
        if (part["status"] is { } status)
        {
            part.Remove("status");
            history.Status = status;
        }

        if (part["events"] is JsonArray events)
        {
            var list = events.ToList();
            events.Clear();
            foreach (var one in list)
            {
                history.Events.Add(one);
            }
        }

        if (JsonRead.Truthy(part["last"]))
        {
            history.Done.TrySetResult(HistoryOutcome.Ok);
        }
    }

    private void EndNode(string nodeId, string reason, HistoryOutcome histories)
    {
        lock (_lock)
        {
            if (_links.Remove(nodeId, out var link))
            {
                Drop(link, histories);
            }

            foreach (var sub in SubsOf(nodeId))
            {
                sub.Tell("closed", reason);
                Remove(sub);
            }
        }
    }

    private static void Drop(NodeLink link, HistoryOutcome histories)
    {
        link.Socket.End();
        foreach (var history in link.Histories.Values)
        {
            history.Done.TrySetResult(histories);
        }
    }

    private List<Subscription> SubsOf(string nodeId) => [.. _subs.Values.Where(s => s.NodeId == nodeId)];

    private void Remove(Subscription sub)
    {
        _subs.Remove(sub.Id);
        sub.Page.Subs.Remove(sub.PageSub);
    }

    private void Cancel(Subscription sub)
    {
        Remove(sub);
        _links.GetValueOrDefault(sub.NodeId)?.Socket.Post(new JsonObject { ["type"] = "chat_end", ["sub"] = sub.Id });
    }
}
