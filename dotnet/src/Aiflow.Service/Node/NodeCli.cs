using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Modes;
using Aiflow.Server.Nodes;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Node;

/// <summary>The <c>node</c> of <c>/api/state</c> of every local panel: <see cref="NodeCli.PanelInfo"/>.</summary>
public sealed class PanelNode : IPanelNode
{
    public JsonNode? Info() => NodeCli.PanelInfo();
}

/// <summary>The result of <see cref="NodeCli.Pair"/>; without <paramref name="Joined"/> the message says why.</summary>
public sealed record JoinResult(bool Joined, string NodeId, string Fingerprint, string Origin, string Message);

/// <summary><c>aiflow node join|status|leave</c> and the link of this machine to the server for the panel.</summary>
public static class NodeCli
{
    /// <summary>The text of each state: (Russian, English).</summary>
    public static readonly IReadOnlyDictionary<string, (string Ru, string En)> StatusText =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["not_joined"] = ("не в сервере: aiflow node join <адрес> --code <код>", "not joined: aiflow node join <origin> --code <code>"),
            ["outdated"] = ("подключите заново с кодом из панели сервера", "connect again with a code from the panel of the server"),
            ["approved"] = ("подключена", "connected"),
            ["revoked"] = ("отозвана сервером", "revoked by the server"),
        };

    /// <summary>
    /// Connects this computer to the server with a one-time code of its panel, without output. The key of the node stays,
    /// so the server knows it again; the first join, <paramref name="fresh"/> and a key that the server itself refused as
    /// revoked make a new one. Before the server is proven nothing is written: a failed join leaves the key, the old
    /// connection and its status as they are. A bad address or code and an unreachable server throw <see cref="AiflowError"/>.
    /// </summary>
    public static JoinResult Pair(string? origin, string? code, string? name, bool fresh, TimeProvider clock)
    {
        origin = NodeHttp.NormalizeOrigin(origin);
        var secret = PairingCode.Derive(PairingCode.Normalize(code) ?? throw new AiflowError(L(
            "нужен код из панели сервера: 16 букв и цифр, XXXX-XXXX-XXXX-XXXX",
            "a code from the panel of the server is needed: 16 letters and digits, XXXX-XXXX-XXXX-XXXX")));
        name = DefaultName(name);
        var isNew = fresh || !File.Exists(NodeFiles.KeyPath());
        var key = isNew ? NodeIdentity.NewKey() : NodeIdentity.Load();
        try
        {
            var outcome = NodePairing.Pair(origin, secret, name, key);
            if (outcome.Revoked && !isNew)
            {
                // only the server that knows the code can say this: the same code is still good for a new key
                key.Dispose();
                key = NodeIdentity.NewKey();
                isNew = true;
                outcome = NodePairing.Pair(origin, secret, name, key);
            }

            var nid = NodeIdentity.IdOf(key);
            var fp = NodeIdentity.Fingerprint(nid);
            if (outcome.ServerKey is null)
            {
                return new JoinResult(false, nid, fp, origin, L("вход не выполнен: ", "join failed: ") + outcome.Message);
            }

            Save(origin, name, nid, outcome.ServerKey, isNew ? NodeIdentity.PrivatePem(key) : null, clock);
            return new JoinResult(true, nid, fp, origin, L("компьютер подключён к серверу", "the computer is connected to the server"));
        }
        finally
        {
            key.Dispose();
        }
    }

    /// <summary>The key and <c>node.json</c> change together: when the second cannot be written, the old key comes back.</summary>
    private static void Save(string origin, string name, string nid, string serverKey, string? newKey, TimeProvider clock)
    {
        Directory.CreateDirectory(NodeFiles.Dir());
        var old = newKey is not null && File.Exists(NodeFiles.KeyPath()) ? File.ReadAllText(NodeFiles.KeyPath()) : null;
        if (newKey is not null)
        {
            NodeIdentity.WriteKey(newKey);
        }

        try
        {
            AiflowJson.Write(NodeFiles.FileOf("node.json"), new JsonObject
            {
                ["origin"] = origin,
                ["name"] = name,
                ["node_id"] = nid,
                ["server_key"] = serverKey,
                ["joined_at"] = NodeFiles.Zulu(clock),
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (old is not null)
            {
                NodeIdentity.WriteKey(old);
            }
            else if (newKey is not null)
            {
                File.Delete(NodeFiles.KeyPath());
            }

            throw;
        }

        var prev = NodeFiles.LoadStatus();
        NodeFiles.SaveStatus(new JsonObject
        {
            ["node_id"] = nid,
            ["status"] = "approved",
            ["last_ok_at"] = NodeFiles.Zulu(clock),
            ["last_error"] = null,
            ["last_state_at"] = JsonRead.AsString(prev["node_id"]) == nid ? prev["last_state_at"]?.DeepClone() : null,
            ["seq"] = JsonRead.Int(JsonRead.Or(prev["seq"], 0)) ?? 0,
        });
    }

    /// <summary><c>aiflow node join</c>: <see cref="Pair"/> that prints the id, the fingerprint and the result.</summary>
    public static int Join(
        string? origin, string? code, string? name, bool fresh, TextWriter stdout, TextWriter stderr, TimeProvider clock)
    {
        var r = Pair(origin, code, name, fresh, clock);
        if (!r.Joined)
        {
            stderr.Write(r.Message + "\n");
            return 2;
        }

        stdout.Write($"node_id: {r.NodeId}\n");
        stdout.Write($"fingerprint: {r.Fingerprint}\n");
        stdout.Write(r.Message + "\n");
        return 0;
    }

    /// <summary><c>aiflow node leave</c>: deletes the key, <c>node.json</c> and <c>status.json</c>.</summary>
    public static int Leave(bool quiet, TextWriter? stdout = null)
    {
        foreach (var file in new[] { NodeFiles.KeyPath(), NodeFiles.FileOf("node.json"), NodeFiles.FileOf("status.json") })
        {
            // a missing file is no error, and no node folder is none either
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }

        if (!quiet)
        {
            stdout?.Write(L("нода вышла из сервера: ключ и настройки удалены", "the node left the server: the key and settings are removed") + "\n");
        }

        return 0;
    }

    /// <summary>
    /// The state of the node, as <c>aiflow node status --json</c> prints it: <c>{node_id, origin, name, status,
    /// last_ok_at, last_error, last_state_at, seq, last_pass_at, passes, service_running, chats}</c>.
    /// </summary>
    public static JsonObject Status()
    {
        var node = NodeFiles.LoadNode();
        var st = NodeFiles.LoadStatus();
        var passes = AiflowJson.Read(NodeFiles.FileOf("passes.json")) as JsonObject ?? [];
        var state = "not_joined";
        if (node is not null)
        {
            state = !JsonRead.Truthy(node["server_key"]) ? "outdated"
                : JsonRead.AsString(st["node_id"]) == JsonRead.AsString(node["node_id"]) && JsonRead.AsString(st["status"]) is { } s
                    && NodeFiles.Statuses.Contains(s)
                    ? s
                    : "approved";
        }

        bool running;
        try
        {
            running = ServiceState.Info() is not null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // a broken lock does not hide the status
            running = false;
        }

        return new JsonObject
        {
            ["node_id"] = node?["node_id"]?.DeepClone(),
            ["origin"] = node?["origin"]?.DeepClone(),
            ["name"] = node?["name"]?.DeepClone(),
            ["status"] = state,
            ["last_ok_at"] = st["last_ok_at"]?.DeepClone(),
            ["last_error"] = JsonRead.Truthy(st["last_error"]) ? st["last_error"]!.DeepClone() : null,
            ["last_state_at"] = st["last_state_at"]?.DeepClone(),
            ["seq"] = JsonRead.Int(JsonRead.Or(st["seq"], 0)) ?? 0,
            ["last_pass_at"] = passes["last_pass_at"]?.DeepClone(),
            ["passes"] = JsonRead.Int(JsonRead.Or(passes["passes"], 0)) ?? 0,
            ["service_running"] = running,
            ["chats"] = node is null ? null : Chats(st),
        };
    }

    /// <summary>
    /// The chat socket: <c>{state, error}</c> with a state of <see cref="NodeChats"/>; <c>off</c> while the switch
    /// <c>remote_chats</c> of this machine is off.
    /// </summary>
    private static JsonObject Chats(JsonObject st)
    {
        var stored = st[NodeChats.StatusKey] as JsonObject;
        return GlobalSettings.Read().RemoteChats
            ? new JsonObject { ["state"] = JsonRead.AsString(stored?["state"]) ?? NodeChats.Connecting, ["error"] = stored?["error"]?.DeepClone() }
            : new JsonObject { ["state"] = NodeChats.Off, ["error"] = null };
    }

    /// <summary>The last error is newer than the last success; an outdated node makes no requests, its error is an old one.</summary>
    public static bool Failing(JsonObject s) =>
        JsonRead.AsString(s["status"]) != "outdated" && s["last_error"] is JsonObject err && err.Count > 0
        && (NodeFiles.ParseZulu(err["at"]) ?? 0) > (NodeFiles.ParseZulu(s["last_ok_at"]) ?? 0);

    /// <summary>The state in words without the address: «подключена», «подключена: ошибка — …».</summary>
    public static string StateText(JsonObject s)
    {
        var status = JsonRead.Str(s["status"]);
        var text = StatusText.TryGetValue(status, out var t) ? L(t.Ru, t.En) : status;
        if (Failing(s) && status != "revoked")
        {
            var message = s["last_error"] is JsonObject err && JsonRead.Truthy(err["message"]) ? JsonRead.Str(err["message"]) : string.Empty;
            text += L(": ошибка — ", ": error: ") + NodeFiles.Cut(message, 160);
        }

        return text;
    }

    /// <summary>One line about the server link (<c>aiflow status</c>, the panel); null when not joined.</summary>
    public static string? StatusLine(JsonObject? s = null)
    {
        s ??= Status();
        if (!JsonRead.Truthy(s["origin"]))
        {
            return null;
        }

        var origin = JsonRead.Str(s["origin"]);
        var text = StateText(s);
        return L($"сервер {origin}: {text}", $"server {origin}: {text}");
    }

    /// <summary>The <c>node</c> field of <c>/api/state</c> of the local panel, or null.</summary>
    public static JsonObject? PanelInfo()
    {
        JsonObject s;
        string? line;
        try
        {
            s = Status();
            line = StatusLine(s);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // the panel works without it
            return null;
        }

        if (string.IsNullOrEmpty(line))
        {
            return null;
        }

        return new JsonObject
        {
            ["origin"] = s["origin"]?.DeepClone(),
            ["status"] = s["status"]?.DeepClone(),
            ["error"] = Failing(s),
            ["text"] = line,
            ["state"] = StateText(s),
            ["name"] = s["name"]?.DeepClone(),
            ["fingerprint"] = FingerprintOf(s),
            ["chats"] = s["chats"]?.DeepClone(),
        };
    }

    /// <summary>The link of this machine to the server for the settings form, without paths and keys.</summary>
    public static JsonObject SettingsView()
    {
        var s = Status();
        var message = s["last_error"] is JsonObject err && JsonRead.Truthy(err["message"]) ? JsonRead.Str(err["message"]) : string.Empty;
        return new JsonObject
        {
            ["origin"] = s["origin"]?.DeepClone(),
            ["name"] = s["name"]?.DeepClone(),
            ["status"] = s["status"]?.DeepClone(),
            ["fingerprint"] = FingerprintOf(s),
            ["error"] = Failing(s) ? NodeFiles.Cut(message, 160) : string.Empty,
        };
    }

    /// <summary>
    /// Runs <c>aiflow node</c>: <c>join</c>, <c>leave</c>, or the status as text or (<c>--json</c>) as JSON indented by
    /// two spaces.
    /// </summary>
    /// <param name="code">The code of <c>join</c>; asked for only when the command is <c>join</c>.</param>
    public static int Run(
        string? command, string? origin, Func<string?> code, string? name, bool newKey, bool json, TextWriter stdout,
        TextWriter stderr, TimeProvider clock)
    {
        if (command == "join")
        {
            return Join(origin, code(), name, newKey, stdout, stderr, clock);
        }

        if (command == "leave")
        {
            return Leave(quiet: false, stdout);
        }

        var s = Status();
        if (json)
        {
            stdout.Write(AiflowJson.Indented(s, 2) + "\n");
            return 0;
        }

        stdout.Write((StatusLine(s) ?? L(StatusText["not_joined"].Ru, StatusText["not_joined"].En)) + "\n");
        foreach (var key in new[] { "node_id", "name", "last_ok_at", "last_state_at", "seq", "last_pass_at", "passes", "service_running" })
        {
            stdout.Write($"  {key}: {JsonRead.Str(s[key])}\n");
        }

        if (s["chats"] is JsonObject chats)
        {
            stdout.Write($"  chats: {JsonRead.Str(chats["state"])} {JsonRead.AsString(chats["error"])}".TrimEnd() + "\n");
        }

        if (JsonRead.Truthy(s["last_error"]))
        {
            var err = s["last_error"] as JsonObject;
            stdout.Write($"  last_error: {JsonRead.Str(err?["at"])} {JsonRead.Str(err?["message"])}\n");
        }

        return 0;
    }

    /// <summary>
    /// The default name of the node: the host name; whitespace collapsed, at most 64 characters, <c>node</c> when empty.
    /// </summary>
    public static string DefaultName(string? name)
    {
        var text = string.IsNullOrEmpty(name) ? HostName() : name;
        var collapsed = NodeFiles.Cut(string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), 64);
        return collapsed.Length > 0 ? collapsed : "node";
    }

    private static string? FingerprintOf(JsonObject s) =>
        JsonRead.Truthy(s["node_id"]) ? NodeIdentity.Fingerprint(JsonRead.Str(s["node_id"])) : null;

    private static string HostName()
    {
        try
        {
            var host = Dns.GetHostName();
            return string.IsNullOrEmpty(host) ? "node" : host;
        }
        catch (SocketException)
        {
            return "node";
        }
    }
}
