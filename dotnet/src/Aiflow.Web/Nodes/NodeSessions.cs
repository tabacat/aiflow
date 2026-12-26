namespace Aiflow.Server.Nodes;

/// <summary>The live sessions of the nodes, only in memory: after a restart of the server each node makes a new one.</summary>
public sealed class NodeSessions(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, NodeSession> _sessions = new(StringComparer.Ordinal);

    public void Add(NodeSession session)
    {
        lock (_lock)
        {
            _sessions[session.Id] = session;
        }
    }

    /// <summary>The session, or <c>null</c> when it is unknown, over or ended.</summary>
    public NodeSession? Find(string? id)
    {
        lock (_lock)
        {
            return id is not null && _sessions.TryGetValue(id, out var session) && session.ExpiresAt > time.GetUtcNow() ? session : null;
        }
    }

    /// <summary>Ends every session of the node.</summary>
    public void EndNode(string nodeId) => Remove(s => s.NodeId == nodeId);

    /// <summary>Forgets the sessions that are over.</summary>
    public void Purge()
    {
        var now = time.GetUtcNow();
        Remove(s => s.ExpiresAt <= now);
    }

    private void Remove(Func<NodeSession, bool> which)
    {
        lock (_lock)
        {
            foreach (var session in _sessions.Values.Where(which).ToList())
            {
                _sessions.Remove(session.Id);
            }
        }
    }
}

/// <summary>One session: its node, its keys and the request ids it has seen.</summary>
public sealed class NodeSession(string id, string nodeId, SessionKeys keys, DateTimeOffset expiresAt)
{
    /// <summary>A node sends a few requests in a minute. More than this in one session is a broken node.</summary>
    private const int MaxRequests = 100_000;

    private readonly Lock _lock = new();
    private readonly HashSet<string> _requests = new(StringComparer.Ordinal);

    public string Id { get; } = id;

    public string NodeId { get; } = nodeId;

    public SessionKeys Keys { get; } = keys;

    public DateTimeOffset ExpiresAt { get; } = expiresAt;

    /// <summary>True for the first use of a request id. Only for an opened request: a forged one must not use up the id.</summary>
    public bool Accept(string requestId)
    {
        lock (_lock)
        {
            return _requests.Count < MaxRequests && _requests.Add(requestId);
        }
    }
}
