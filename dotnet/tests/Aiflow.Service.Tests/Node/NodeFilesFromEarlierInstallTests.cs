using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Nodes;
using Aiflow.Service.Node;
using Aiflow.Testing;

namespace Aiflow.Service.Tests.Node;

/// <summary>
/// A node that an earlier install of aiflow joined: its <c>key.pem</c> (PKCS#8 of <c>openssl genpkey</c> or SEC1 of
/// <c>openssl ecparam</c>), <c>node.json</c> and <c>status.json</c> in the indented shape that install wrote. The code
/// reads the files, asks for a new connection, and keeps the node id when the user connects the computer with a code. Its
/// <c>seen.json</c> answers a redelivered command.
/// </summary>
public sealed class NodeFilesFromEarlierInstallTests : NodeClientCase
{
    [Theory]
    [InlineData("pkcs8")]
    [InlineData("sec1")]
    public async Task Node_files_of_an_earlier_install_are_outdated_until_a_join_with_the_same_key(string format)
    {
        await using var stub = await NodeServerStub.StartAsync();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spki = key.ExportSubjectPublicKeyInfo();
        var nid = NodeKey.ComputeNodeId(spki);
        Directory.CreateDirectory(NodeFiles.Dir());
        File.WriteAllText(NodeFiles.KeyPath(), (format == "pkcs8" ? key.ExportPkcs8PrivateKeyPem() : key.ExportECPrivateKeyPem()) + "\n");
        File.WriteAllText(NodeFiles.FileOf("node.json"),
            "{\n  \"origin\": \"" + stub.Origin + "\",\n  \"name\": \"old-box\",\n  \"node_id\": \"" + nid
            + "\",\n  \"joined_at\": \"2026-02-01T08:00:00Z\"\n}\n");
        File.WriteAllText(NodeFiles.FileOf("status.json"),
            "{\n  \"node_id\": \"" + nid + "\",\n  \"status\": \"approved\",\n  \"last_ok_at\": \"2026-02-28T08:00:00Z\",\n"
            + "  \"last_error\": null,\n  \"last_state_at\": \"2026-02-28T08:00:00Z\",\n  \"seq\": 1772265600000\n}\n");

        Assert.Equal(nid, NodeIdentity.KeyId());
        Assert.Null(Client(start: false).Ready());
        var s = NodeCli.Status();
        Assert.Equal((nid, stub.Origin, "old-box", "outdated", 1772265600000L),
            (JsonRead.Str(s["node_id"]), JsonRead.Str(s["origin"]), JsonRead.Str(s["name"]), JsonRead.Str(s["status"]), JsonRead.Int(s["seq"])));
        using var stdout = new StringWriter();
        Assert.Equal(0, NodeCli.Run("status", null, () => null, null, false, false, stdout, TextWriter.Null, Clock));
        Assert.Contains($"сервер {stub.Origin}: подключите заново с кодом из панели сервера\n", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains($"  node_id: {nid}\n", stdout.ToString(), StringComparison.Ordinal);

        Assert.Equal(nid, Join(stub));
        Assert.NotNull(Client(start: false).Ready());
        s = NodeCli.Status();
        Assert.Equal(("approved", 1772265600000L), (JsonRead.Str(s["status"]), JsonRead.Int(s["seq"])));
    }

    [Fact]
    public async Task Seen_json_of_an_earlier_install_answers_a_redelivery_without_running_it()
    {
        await using var stub = await NodeServerStub.StartAsync();
        Join(stub);
        File.WriteAllText(NodeFiles.FileOf("seen.json"),
            "{\n  \"results\": [\n    [\n      \"cmd-1\",\n      {\n        \"ok\": true,\n        \"data\": {\n"
            + "          \"id\": \"add-a-dark-theme\"\n        },\n        \"error\": null\n      }\n    ]\n  ]\n}\n");
        stub.Commands.Enqueue(new JsonObject
        {
            ["id"] = "cmd-1",
            ["project"] = Key,
            ["action"] = "enqueue",
            ["value"] = new JsonObject { ["title"] = "Add a dark theme", ["text"] = "Тёмная тема в настройках." },
        });

        Client();

        var result = Wait(() => stub.Results.FirstOrDefault());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"ok":true,"data":{"id":"add-a-dark-theme"},"error":null}"""), result));
        Assert.Equal("/node/v2/commands/cmd-1/result", stub.Requests.Last(r => r.Path.EndsWith("/result", StringComparison.Ordinal)).Path);
        Assert.Empty(Store.Tasks());
        Assert.DoesNotContain(Logged, l => !l.StartsWith("node: chats:", StringComparison.Ordinal)); // the stub has no chat address
    }
}
