using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Modes;
using Aiflow.Server.Nodes;
using Aiflow.Service.Actions;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Node;

/// <summary>The node client as the service sees it: a poke after a queue pass, and a stop.</summary>
public interface INodeClient
{
    /// <summary>The snapshot may have changed (a queue pass ended, the groups or a pause at a limit changed): send it if so.</summary>
    void Poke();

    /// <summary>The user switched the chats through the server on or off: the snapshot and the socket follow at once.</summary>
    void ChatsChanged();

    /// <summary>The node joined a server: the threads read the new settings now, not at the next check.</summary>
    void Joined();

    /// <summary>Stops the threads; a positive <paramref name="wait"/> waits for them.</summary>
    void Close(TimeSpan wait);
}

/// <summary>
/// The threads of the server node in the service. <c>node-state</c> sends the snapshot of the projects
/// (<see cref="RemoteState.State"/>) when it changed or the heartbeat is due; <c>node-commands</c>
/// long-polls the commands of the server, runs them as actions of the service and posts the results
/// (<c>seen.json</c> keeps them, so that a redelivered command is not run twice); <c>node-chats</c> gives the chats of the
/// sessions over a socket (<see cref="NodeChats"/>). Without <c>node.json</c> the threads only wait for a join; an
/// outdated, revoked or unknown node makes no requests until it joins again. Every request goes in a session
/// (<see cref="GetSession"/>) that both sides proved with their keys; only a sealed answer is believed.
/// The threads wait on events, never sleep, and never die: a failure is one log line and a retry with backoff.
/// </summary>
public sealed class NodeClient : INodeClient
{
    /// <summary>The session is renewed when less than 10 minutes are left.</summary>
    public const double SessionMargin = 600;

    /// <summary>The most results of commands kept in <c>seen.json</c>.</summary>
    public const int SeenMax = 1000;

    /// <summary>The time for all files of one message, in seconds.</summary>
    public const double FilesTime = 300;

    /// <summary>The files are here at least so many seconds before their command expires, or the message is not sent.</summary>
    public const double FilesMargin = 30;

    // what the clock alone changes in the limits, and the time of a read that may have brought the same use
    private static readonly HashSet<string> ClockLimits = new(StringComparer.Ordinal) { "elapsed", "target_percent", "runs_out_at", "fetched_at" };

    private const int FileAttempts = 3;

    private const double TakenTimeout = 10;

    private readonly Func<IEnumerable<KeyValuePair<string, Store>>> _stores;
    private readonly Func<JsonObject, string, (int Status, JsonObject Body)> _run;
    private readonly Func<string, Store, JsonObject> _projectState;
    private readonly Func<JsonNode?>? _limits;
    private readonly TimeProvider _clock;
    private readonly Action<string> _log;
    private readonly ManualResetEventSlim _stop = new();
    private readonly ManualResetEventSlim _changed = new();
    private readonly ManualResetEventSlim _joined = new(); // wakes node-commands, which does not care about a poke
    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _logged = new(StringComparer.Ordinal);
    private readonly List<Thread> _threads = [];
    private readonly NodeChats _chats;
    private readonly CancellationTokenSource _chatsEnd = new();
    private Ident? _ident;
    private volatile bool _rejoined;
    private volatile int _joins; // grows with each new ident: the loops start afresh
    private Session? _session;
    private Ident? _blocked; // the ident the server gives no session to (revoked, unknown)
    private OrderedDictionary<string, JsonNode?> _seen;
    private long _filesStart; // when the command that runs now started
    private double _filesTime; // and how many seconds its files have from then on

    /// <param name="stores">The projects of the service by key.</param>
    /// <param name="run">The actions of the service: (body, origin) → (HTTP status, answer).</param>
    /// <param name="projectState">The state of one project for the snapshot.</param>
    /// <param name="clock">"Now" of the session, the snapshot and the retries.</param>
    /// <param name="log">One line of the service log (without the time stamp).</param>
    /// <param name="files">What the actions of <paramref name="run"/> get the files of a message from; the client serves it.</param>
    /// <param name="limits">The usage limits of the service for the snapshot; null: it has none.</param>
    public NodeClient(Func<IEnumerable<KeyValuePair<string, Store>>> stores, Func<JsonObject, string, (int Status, JsonObject Body)> run,
        Func<string, Store, JsonObject> projectState, TimeProvider clock, Action<string> log, RemoteFiles? files = null,
        Func<JsonNode?>? limits = null)
    {
        if (files is not null)
        {
            (files.Fetch, files.Taken) = (FetchFile, FileTaken);
        }

        _stores = stores;
        _run = run;
        _projectState = projectState;
        _limits = limits;
        _clock = clock;
        _log = log;
        _seen = LoadSeen();
        _chats = new NodeChats(this, stores, new Sessions.SessionFeed(), log);
    }

    /// <summary>
    /// The client of a running service over its projects, its actions (they hurry the service) and its session cache,
    /// with its threads started.
    /// </summary>
    public static NodeClient ForHost(ServiceHost host)
    {
        var projects = new LocalProjects(() => host.State.Client.Projects(), host.Seams.Clock, sessions: host.Sessions,
            cache: host.StateCache, log: host.LogLine);
        var files = new RemoteFiles();
        var actions = PanelHost.ActionsOf(projects, host, null, host.Seams, files: files);
        return new NodeClient(projects.Stores, actions.Run, projects.ProjectState, host.Seams.Clock, host.LogLine, files,
            () => host.Limits.Limits()).Start();
    }

    /// <summary>
    /// SHA-256 of the snapshot without <c>now</c> (at any depth), <c>seq</c> and, in <c>limits</c>, what changes without a
    /// change of the use; keys sorted.
    /// </summary>
    public static string SnapshotHash(JsonNode? snapshot)
    {
        var text = Canonical(snapshot, inLimits: false)?.ToJsonString() ?? "null";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <inheritdoc/>
    public void Poke() => _changed.Set();

    /// <inheritdoc/>
    public void ChatsChanged()
    {
        _changed.Set();
        _chats.Wake();
    }

    /// <inheritdoc/>
    public void Joined()
    {
        // without the lock: a request to a dead server may hold it
        _rejoined = true;
        _joined.Set();
        _changed.Set();
        _chats.Wake();
    }

    /// <summary>Starts the threads <c>node-state</c>, <c>node-commands</c> and <c>node-chats</c>.</summary>
    public NodeClient Start()
    {
        _threads.Add(new Thread(StateLoop) { IsBackground = true, Name = "node-state" });
        _threads.Add(new Thread(CommandsLoop) { IsBackground = true, Name = "node-commands" });
        _threads.Add(new Thread(() => _chats.RunAsync(_chatsEnd.Token).GetAwaiter().GetResult()) { IsBackground = true, Name = "node-chats" });
        foreach (var thread in _threads)
        {
            thread.Start();
        }

        return this;
    }

    /// <inheritdoc/>
    public void Close(TimeSpan wait)
    {
        _stop.Set();
        _changed.Set();
        _chatsEnd.Cancel();
        _joined.Set();
        if (wait > TimeSpan.Zero)
        {
            foreach (var thread in _threads)
            {
                thread.Join(wait);
            }
        }
    }

    /// <summary>The ident of the node when the server may be called now, else null.</summary>
    public Ident? Ready()
    {
        var ident = CurrentIdent();
        lock (_lock)
        {
            return ident is null || ident == _blocked ? null : ident;
        }
    }

    /// <summary>Runs one command of the server as an action of the service → <c>{ok, data, error}</c>.</summary>
    public JsonObject Execute(JsonObject cmd)
    {
        var expires = NodeFiles.ParseZulu(cmd["expires_at"]);
        if (expires < Now())
        {
            return new JsonObject { ["ok"] = false, ["data"] = null, ["error"] = "expired" };
        }

        _filesStart = _clock.GetTimestamp();
        _filesTime = Math.Min(FilesTime, (expires ?? double.PositiveInfinity) - FilesMargin - Now());

        if (JsonRead.AsString(cmd["action"]) is not { Length: > 0 } action)
        {
            return new JsonObject { ["ok"] = false, ["data"] = null, ["error"] = "bad_command" };
        }

        var body = new JsonObject
        {
            ["action"] = action,
            ["project"] = cmd["project"]?.DeepClone(),
            ["id"] = cmd["task"]?.DeepClone(),
            ["value"] = cmd["value"]?.DeepClone(),
            ["later"] = JsonRead.Truthy(cmd["later"]),
        };
        var issuedBy = JsonRead.Truthy(cmd["issued_by"]) ? JsonRead.Str(cmd["issued_by"]) : "?";
        int code;
        JsonObject data;
        try
        {
            (code, data) = _run(body, ActionTexts.RemotePrefix + issuedBy);
        }
        catch (Exception e)
        {
            // a failed action is an answer to the server, not the end of the thread
            (code, data) = (500, new JsonObject { ["error"] = e.Message is { Length: > 0 } m ? m : e.GetType().Name });
        }

        if (code == 200)
        {
            return new JsonObject { ["ok"] = true, ["data"] = data, ["error"] = null };
        }

        var error = JsonRead.Truthy(data["error"]) ? JsonRead.Str(data["error"]) : $"HTTP {code}";
        return new JsonObject { ["ok"] = false, ["data"] = data, ["error"] = error };
    }

    private static JsonNode? Canonical(JsonNode? value, bool inLimits, bool top = true) => value switch
    {
        JsonObject o => new JsonObject(o.Where(kv => kv.Key is not ("now" or "seq") && !(inLimits && ClockLimits.Contains(kv.Key)))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => KeyValuePair.Create(kv.Key, Canonical(kv.Value, inLimits || (top && kv.Key == "limits"), top: false)))),
        JsonArray a => new JsonArray([.. a.Select(x => Canonical(x, inLimits, top: false))]),
        _ => value?.DeepClone(),
    };

    private double Now() => _clock.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0;

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds));

    private Ident? CurrentIdent()
    {
        var node = NodeFiles.LoadNode();
        // without a server key (an earlier version joined) there is nobody to talk to
        var ident = node is null || !JsonRead.Truthy(node["server_key"])
            ? null
            : new Ident(JsonRead.Str(node["origin"]), JsonRead.Str(node["node_id"]), JsonRead.Str(node["server_key"]),
                JsonRead.Truthy(node["joined_at"]) ? JsonRead.Str(node["joined_at"]) : null);
        lock (_lock)
        {
            if (ident != _ident || _rejoined)
            {
                _rejoined = false;
                (_ident, _session) = (ident, null);
                _joins++;
                var status = NodeFiles.LoadStatus();
                _blocked = ident is not null && JsonRead.AsString(status["node_id"]) == ident.NodeId
                    && JsonRead.AsString(status["status"]) is "revoked" or "not_joined"
                    ? ident
                    : null;
                _changed.Set();
            }
        }

        return ident;
    }

    private void LogOnce(string where, string text)
    {
        lock (_logged)
        {
            if (_logged.TryGetValue(where, out var last) && last == text)
            {
                return;
            }

            _logged[where] = text;
        }

        Try(() => _log($"node: {where}: {text}"));
    }

    private void Fail(string where, Exception e)
    {
        var text = e.Message is { Length: > 0 } m ? m : e.GetType().Name;
        Try(() => NodeFiles.RecordError(text, _clock));
        LogOnce(where, text);
    }

    private void Ok(string where)
    {
        lock (_logged)
        {
            _logged.Remove(where);
        }

        NodeFiles.SaveStatus(new JsonObject { ["last_ok_at"] = NodeFiles.Zulu(_clock) });
    }

    private static void Try(Action write)
    {
        try
        {
            write();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // the status file and the log are reports: a failed write never stops the thread
        }
    }

    /// <summary>
    /// The live session, or a new one: none yet, less than <see cref="SessionMargin"/> left, or <paramref name="stale"/> is
    /// the one that the server did not know. A refusal counts only with the signature of the server of the join: then a
    /// revoked or unknown node records its status and throws <see cref="BlockedException"/>.
    /// </summary>
    public Session GetSession(Ident ident, Session? stale = null)
    {
        lock (_lock)
        {
            if (_session is { } live && live != stale && live.Owner == ident && Now() < live.Expires - SessionMargin)
            {
                return live;
            }

            if (!NodeKey.TryParsePublicKey(ident.ServerKey, out var serverKey, out var serverId))
            {
                throw new AiflowError(L("ключ сервера в node.json испорчен: подключите компьютер заново",
                    "the server key in node.json is broken: connect the computer again"));
            }

            using var server = serverKey;
            using var key = NodeIdentity.Load();
            if (NodeIdentity.IdOf(key) != ident.NodeId)
            {
                throw new AiflowError(L("key.pem не от этого подключения", "key.pem is not the key of this connection"));
            }

            using var ephemeral = NodeHandshake.NewEphemeral();
            var request = new NodeDtos.SessionRequest { NodeId = ident.NodeId, EphemeralKey = NodeHandshake.PublicOf(ephemeral) };
            request = request with { Signature = NodeKey.Sign(key, NodeHandshake.SessionRequest(ident.Origin, serverId, request)) };
            var (code, data) = NodeHttp.Request("POST", ident.Origin, NodeProtocol.PathPrefix + "/session",
                JsonSerializer.SerializeToNode(request, NodeProtocol.Json)!);
            var answer = data as JsonObject ?? [];
            string Field(string name) => JsonRead.AsString(answer[name]) ?? string.Empty;
            if (code == 200)
            {
                var response = new NodeDtos.SessionResponse(
                    Field("session_id"), Field("ephemeral_key"), Field("expires_at"), Field("signature"));
                var transcript = NodeHandshake.SessionAnswer(ident.Origin, serverId, request, response);
                if (!NodeKey.Verify(server, response.Signature, transcript)
                    || NodeHandshake.SharedSecret(ephemeral, response.EphemeralKey) is not { } secret)
                {
                    throw NotConfirmed();
                }

                var now = Now();
                _session = new Session(ident, response.SessionId, NodeHandshake.DeriveKeys(secret, transcript),
                    Math.Min(NodeFiles.ParseZulu(response.ExpiresAt) ?? now + 3600, now + 3600));
                CryptographicOperations.ZeroMemory(secret);
                NodeFiles.SaveStatus(new JsonObject { ["node_id"] = ident.NodeId, ["status"] = "approved", ["last_ok_at"] = NodeFiles.Zulu(_clock) });
                return _session;
            }

            var error = Field("error");
            if (!NodeKey.Verify(server, Field("signature"),
                NodeHandshake.SessionRefusal(ident.Origin, serverId, request, code, error, Field("message"))))
            {
                throw Field("signature").Length > 0 ? NotConfirmed() : new AiflowError(NodeHttp.ErrorText(code, data));
            }

            if (error == "revoked")
            {
                _blocked = ident;
                NodeFiles.SaveStatus(new JsonObject { ["node_id"] = ident.NodeId, ["status"] = "revoked" });
                NodeFiles.RecordError(L("сервер отозвал этот компьютер: подключите его заново с новым кодом",
                    "the server revoked this computer: connect it again with a new code"), _clock);
                throw new BlockedException("revoked");
            }

            if (error == "unknown_node")
            {
                _blocked = ident;
                NodeFiles.SaveStatus(new JsonObject { ["node_id"] = ident.NodeId, ["status"] = "not_joined" });
                NodeFiles.RecordError(L("сервер не знает этот компьютер: подключите его заново с новым кодом",
                    "the server does not know this computer: connect it again with a new code"), _clock);
                throw new BlockedException("not_joined");
            }

            throw new AiflowError(NodeHttp.ErrorText(code, data));
        }
    }

    private static AiflowError NotConfirmed() =>
        new(L("сервер не подтвердил свой ключ", "the server did not confirm its key"));

    /// <summary>
    /// A sealed request → the opened answer. The server does not know the session (a restart): one new session and one
    /// retry. Any other refusal, and an answer that the server did not seal, throws <see cref="AiflowError"/>.
    /// </summary>
    public JsonNode? Call(Ident ident, string method, string path, byte[] body, double timeout = 30)
    {
        var (code, answer) = Exchange(ident, method, path, body, timeout);
        return code == 200 ? NodeHttp.Parse(answer) : throw new AiflowError(NodeHttp.ErrorText(code, NodeHttp.Parse(answer)));
    }

    // the status and the body of the answer; that of a 200 is opened, and one that the server did not seal throws
    private (int Code, byte[] Answer) Exchange(Ident ident, string method, string path, byte[] body, double timeout)
    {
        var session = GetSession(ident);
        var (code, id, answer) = Send(session, method, path, body, timeout);
        if (code == 401)
        {
            session = GetSession(ident, session);
            (code, id, answer) = Send(session, method, path, body, timeout);
        }

        if (code != 200)
        {
            return (code, answer);
        }

        return session.Keys.OpenAnswer(method, NodeProtocol.PathPrefix + path, session.Id, id, code, answer) is { } opened
            ? (code, opened)
            : throw NotConfirmed();
    }

    // what is left of the time for the files of the command that runs now
    private double FilesLeft() => _filesTime - _clock.GetElapsedTime(_filesStart).TotalSeconds;

    // Reading does not delete the file on the server, so a request that failed is made again. The reason of a failure goes
    // only into the log of this machine, without the id: whoever has the id could name the file in a command.
    private byte[]? FetchFile(string id)
    {
        for (var attempt = 1; attempt <= FileAttempts; attempt++)
        {
            string failure;
            try
            {
                if (FilesLeft() is not (> 0 and var left) || Ready() is not { } ident)
                {
                    return null;
                }

                var (code, answer) = Exchange(ident, "POST", $"/files/{id}", [], left);
                if (code == 200)
                {
                    return answer;
                }

                failure = $"HTTP {code}";
                if (code == 404)
                {
                    attempt = FileAttempts;
                }
            }
            catch (BlockedException)
            {
                return null;
            }
            catch (Exception e)
            {
                failure = e.Message;
            }

            Try(() => _log($"node: files: {failure}"));
            if (attempt < FileAttempts)
            {
                _stop.Wait(Seconds(Math.Min(NodeFiles.RetryStart(), FilesLeft())));
            }
        }

        return null;
    }

    // the server deletes the file at once; without that it does so when the command is final
    private void FileTaken(string id)
    {
        try
        {
            if (FilesLeft() is > 0 and var left && Ready() is { } ident)
            {
                Exchange(ident, "POST", $"/files/{id}/taken", [], Math.Min(TakenTimeout, left));
            }
        }
        catch (Exception e)
        {
            Try(() => _log($"node: files: {e.Message}"));
        }
    }

    private static (int Code, string Id, byte[] Answer) Send(Session session, string method, string path, byte[] body, double timeout)
    {
        var id = NodeKey.NewSecret();
        path = NodeProtocol.PathPrefix + path;
        var (code, answer) = NodeHttp.Send(method, session.Owner.Origin, path, session.Keys.SealRequest(method, path, session.Id, id, body),
            SealedRequests.ContentType, [new(SealedRequests.SessionHeader, session.Id), new(SealedRequests.RequestHeader, id)], timeout);
        return (code, id, answer);
    }

    /// <summary>The state of the projects for the server.</summary>
    public JsonObject Snapshot(long seq = 0) => RemoteState.State(_stores(), _projectState, seq, _clock, limits: Limits());

    private JsonNode? Limits()
    {
        try
        {
            return _limits?.Invoke();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // the projects go to the server also without the limits; the type only, a text may carry a request
            LogOnce("limits", e.GetType().Name);
            return null;
        }
    }

    private void StateLoop()
    {
        string? lastHash = null;
        double lastSent = 0, retryAt = 0, backoff = NodeFiles.RetryStart();
        var dirty = true;
        var joins = 0;
        while (!_stop.IsSet)
        {
            if (_changed.IsSet)
            {
                _changed.Reset();
                dirty = true;
            }

            var ident = Ready();
            if (joins != _joins)
            {
                // another server or a new join: the pauses and the last snapshot of the old one do not count
                joins = _joins;
                (lastHash, lastSent, retryAt, backoff, dirty) = (null, 0, 0, NodeFiles.RetryStart(), true);
            }

            var now = Now();
            if (ident is null || now < retryAt)
            {
                _changed.Wait(Seconds(ident is null ? 2.0 : Math.Min(2.0, retryAt - now)));
                continue;
            }

            var heartbeat = NodeFiles.Heartbeat();
            var due = now - lastSent >= heartbeat;
            if (!dirty && !due)
            {
                _changed.Wait(Seconds(Math.Min(2.0, lastSent + heartbeat - now)));
                continue;
            }

            try
            {
                var snap = Snapshot();
                var hash = SnapshotHash(snap);
                if (hash == lastHash && !due)
                {
                    dirty = false;
                    continue;
                }

                snap["seq"] = NodeFiles.NextSeq(_clock);
                Call(ident, "PUT", "/state", NodeHttp.Gzip(NodeHttp.JsonBytes(snap)));
                (lastHash, lastSent, dirty, backoff) = (hash, Now(), false, NodeFiles.RetryStart());
                NodeFiles.SaveStatus(new JsonObject { ["last_state_at"] = NodeFiles.Zulu(_clock) });
                Ok("state");
            }
            catch (BlockedException)
            {
            }
            catch (Exception e)
            {
                // the thread never dies: the network, the server, a broken project
                Fail("state", e);
                (retryAt, backoff) = (Now() + backoff, Math.Min(backoff * 2, 60));
            }
        }
    }

    private OrderedDictionary<string, JsonNode?> LoadSeen()
    {
        var path = NodeFiles.FileOf("seen.json");
        var seen = new OrderedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        if (!File.Exists(path))
        {
            return seen;
        }

        try
        {
            if (AiflowJson.Parse(File.ReadAllText(path, Encoding.UTF8)) is not JsonObject data || data["results"] is not JsonArray results)
            {
                throw new FormatException("'results'");
            }

            foreach (var item in results)
            {
                if (item is not JsonArray { Count: 2 } pair)
                {
                    throw new FormatException(L("ожидалась пара [id, ответ]", "a pair [id, result] was expected"));
                }

                seen[JsonRead.Str(pair[0])] = pair[1]?.DeepClone();
            }

            return seen;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException
            or ArgumentException or InvalidOperationException)
        {
            _log("node: " + L($"seen.json испорчен, начинаю с пустого: {e.Message}", $"seen.json is corrupt, starting empty: {e.Message}"));
            return new OrderedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        }
    }

    /// <summary>The results of the commands answered so far, by command id, oldest first.</summary>
    public IReadOnlyList<KeyValuePair<string, JsonNode?>> Seen => [.. _seen];

    /// <summary>Remembers the result of a command and writes <c>seen.json</c> (the last <see cref="SeenMax"/>).</summary>
    public void Remember(string id, JsonNode? result)
    {
        _seen[id] = result;
        SaveSeen();
    }

    private void SaveSeen()
    {
        while (_seen.Count > SeenMax)
        {
            _seen.RemoveAt(0);
        }

        var results = new JsonArray();
        foreach (var (id, result) in _seen)
        {
            results.Add(new JsonArray(id, result?.DeepClone()));
        }

        AiflowJson.Write(NodeFiles.FileOf("seen.json"), new JsonObject { ["results"] = results });
    }

    private void Handle(Ident ident, JsonNode? item)
    {
        if (item is not JsonObject cmd || !JsonRead.Truthy(cmd["id"]))
        {
            return;
        }

        var id = JsonRead.Str(cmd["id"]);
        if (!_seen.TryGetValue(id, out var result) || result is null)
        {
            // a redelivery gets the stored result and is not run again
            if (JsonRead.AsString(cmd["action"]) == ActionRegistry.RunWorkflow)
            {
                // Stored before the start: when the service dies during it, the redelivery gets this answer. A second run
                // could deploy twice.
                Remember(id, new JsonObject
                {
                    ["ok"] = false,
                    ["data"] = null,
                    ["error"] = L("aiflow перезапустился во время запуска: неизвестно, запустился ли workflow, проверьте на GitHub",
                        "aiflow restarted during the start: it is not known whether the workflow started, check on GitHub"),
                });
            }

            result = Execute(cmd);
            Remember(id, result);
        }

        // cleaned here, not in Execute: a result stored by an earlier version goes out by the same rule
        var clean = RemoteState.Sanitize(result, _stores().Select(s => s.Value.Root));
        Call(ident, "POST", $"/commands/{id}/result", NodeHttp.JsonBytes(clean!));
    }

    private void CommandsLoop()
    {
        double retryAt = 0, backoff = NodeFiles.RetryStart();
        var joins = 0;
        while (!_stop.IsSet)
        {
            _joined.Reset();
            if (_stop.IsSet)
            {
                return;
            }

            var ident = Ready();
            if (joins != _joins)
            {
                joins = _joins;
                (retryAt, backoff) = (0, NodeFiles.RetryStart());
            }

            if (ident is null)
            {
                // not joined, outdated or revoked: another process may join, look again every 2 s
                _joined.Wait(TimeSpan.FromSeconds(2));
                continue;
            }

            if (Now() < retryAt)
            {
                _joined.Wait(Seconds(Math.Min(2.0, Math.Max(0.05, retryAt - Now()))));
                continue;
            }

            try
            {
                var wait = NodeFiles.PollWait();
                var data = Call(ident, "POST", "/commands/poll", NodeHttp.JsonBytes(new JsonObject { ["wait"] = wait }), timeout: wait + 15);
                if ((data as JsonObject)?["commands"] is JsonArray commands)
                {
                    foreach (var cmd in commands.ToList())
                    {
                        Handle(ident, cmd);
                    }
                }

                backoff = NodeFiles.RetryStart();
                Ok("commands");
            }
            catch (BlockedException)
            {
            }
            catch (Exception e)
            {
                Fail("commands", e);
                (retryAt, backoff) = (Now() + backoff, Math.Min(backoff * 2, 60));
            }
        }
    }

    /// <summary>The node as <c>node.json</c> names it: the server, the node id, the server key and the time of the join.</summary>
    public sealed record Ident(string Origin, string NodeId, string ServerKey, string? JoinedAt);

    /// <summary>A session with the server: whose it is, its keys and when it ends (seconds since the epoch).</summary>
    public sealed record Session(Ident Owner, string Id, SessionKeys Keys, double Expires);

    /// <summary>The server gives no session (revoked, unknown node).</summary>
    public sealed class BlockedException(string status) : Exception(status)
    {
        public string Status { get; } = status;
    }
}
