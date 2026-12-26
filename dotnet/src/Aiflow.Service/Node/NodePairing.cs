using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Nodes;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Node;

/// <summary>
/// The node side of <c>POST /node/v2/pair</c>: the one-time code proves the node to the server and the server to the node.
/// Nothing is written here, and nothing of an answer without a right MAC is believed.
/// </summary>
internal static class NodePairing
{
    /// <summary>
    /// Pairs the key with the server. A lost answer is asked for once more: the server gives the same node the same
    /// result for the same code. An unreachable server throws <see cref="AiflowError"/>.
    /// </summary>
    internal static PairOutcome Pair(string origin, PairingSecret secret, string name, ECDsa key)
    {
        var request = new NodeDtos.PairRequest
        {
            PairingId = secret.Id,
            Origin = origin,
            PublicKey = NodeIdentity.PublicPem(key),
            Name = name,
            PluginVersion = BuildInfo.Version,
            Nonce = NodeKey.NewSecret(),
        };
        request = request with { Signature = NodeKey.Sign(key, NodeHandshake.PairSigned(request)) };
        request = request with { Mac = secret.Mac(NodeHandshake.PairRequest(request)) };
        var body = JsonSerializer.SerializeToNode(request, NodeProtocol.Json)!;

        int status;
        JsonNode? data;
        try
        {
            (status, data) = NodeHttp.Request("POST", origin, NodeProtocol.PathPrefix + "/pair", body);
        }
        catch (NetError)
        {
            try
            {
                (status, data) = NodeHttp.Request("POST", origin, NodeProtocol.PathPrefix + "/pair", body);
            }
            catch (NetError e)
            {
                throw new AiflowError(L($"сервер {origin} недоступен: {e.Message}", $"server {origin} is unreachable: {e.Message}"));
            }
        }

        var answer = data as JsonObject ?? [];
        var mac = JsonRead.AsString(answer["mac"]);
        if (status == 200)
        {
            var serverKey = JsonRead.AsString(answer["server_key"]) ?? string.Empty;
            var nodeId = JsonRead.AsString(answer["node_id"]) ?? string.Empty;
            return nodeId == NodeIdentity.IdOf(key) && secret.Verify(NodeHandshake.PairAnswer(request, serverKey, nodeId), mac)
                ? new PairOutcome(serverKey, false, string.Empty)
                : new PairOutcome(null, false, L(
                    "ответ пришёл не от сервера, который выдал код: подключение не выполнено",
                    "the answer is not from the server that gave the code: not connected"));
        }

        var error = JsonRead.AsString(answer["error"]) ?? string.Empty;
        var message = JsonRead.AsString(answer["message"]) ?? string.Empty;
        var proven = secret.Verify(NodeHandshake.PairRefusal(request, status, error, message), mac);
        return new PairOutcome(null, proven && error == "revoked", Reason(origin, status, error, message, data, proven));
    }

    private static string Reason(string origin, int status, string error, string message, JsonNode? data, bool proven) => (error, status) switch
    {
        ("invalid_code", _) => L(
            "код неизвестен, использован или истёк: возьмите новый в панели сервера",
            "the code is unknown, used or expired: get a new one in the panel of the server"),
        ("code_used", _) when proven => L(
            "код уже использовал другой компьютер: возьмите новый", "another computer used this code already: get a new one"),
        ("invalid_proof", _) when proven => L(
            "сервер не принял код, он больше не действует: возьмите новый", "the server did not accept the code, it is no longer valid: get a new one"),
        ("wrong_origin", _) when proven => L($"у сервера другой адрес, не {origin}: ", "wrong address: ") + message,
        ("revoked", _) when proven => L("сервер отозвал ключ этого компьютера", "the server revoked the key of this computer"),
        // a server of the first protocol has no such path
        (_, 404 or 405) => L("сервер не знает этого способа подключения: сначала обновите сервер", "the server does not know this way to connect: update the server first"),
        _ => NodeHttp.ErrorText(status, data),
    };
}

/// <summary>
/// The result of <see cref="NodePairing.Pair"/>: the proven key of the server, or null with the reason.
/// <paramref name="Revoked"/>: the server itself refused this key, the code is still good for another one.
/// </summary>
internal sealed record PairOutcome(string? ServerKey, bool Revoked, string Message);
