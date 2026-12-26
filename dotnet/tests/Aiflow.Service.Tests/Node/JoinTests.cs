using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Nodes;
using Aiflow.Service.Node;
using Aiflow.Testing;

namespace Aiflow.Service.Tests.Node;

/// <summary>The join of a node with a one-time code: silent, its answers and the files it writes.</summary>
public sealed class JoinTests : ServiceCase
{
    private static JsonObject Read(string name) => (JsonObject)AiflowJson.Read(NodeFiles.FileOf(name))!;

    /// <summary>The texts of the files of the connection that exist.</summary>
    private static List<string> Files() =>
        [.. new[] { "key.pem", "node.json", "status.json" }.Select(NodeFiles.FileOf).Where(File.Exists).Select(File.ReadAllText)];

    private JoinResult Join(NodeServerStub stub, string? code = null, bool fresh = false) => Join(stub.Origin, code ?? stub.NewCode(), fresh);

    private JoinResult Join(string origin, string? code, bool fresh = false)
    {
        var stdout = Console.Out;
        var stderr = Console.Error;
        using var output = new StringWriter();
        Console.SetOut(output);
        Console.SetError(output);
        try
        {
            return NodeCli.Pair(origin, code, "box", fresh, Clock);
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Assert.Equal(string.Empty, output.ToString());
        }
    }

    [Fact]
    public async Task Code_connects_the_computer_and_writes_its_files()
    {
        await using var stub = await NodeServerStub.StartAsync();
        var code = stub.NewCode();

        var r = Join(stub.Origin + "/", code.ToLowerInvariant().Replace('-', ' '));

        Assert.Equal((true, stub.Origin, "компьютер подключён к серверу"), (r.Joined, r.Origin, r.Message));
        Assert.Equal(NodeIdentity.KeyId(), r.NodeId);
        Assert.Equal(NodeIdentity.Fingerprint(r.NodeId), r.Fingerprint);
        Assert.Equal(r.NodeId, Assert.Single(stub.Nodes.Keys));
        Assert.Equal("box", stub.Nodes[r.NodeId].Name);
        var node = Read("node.json");
        Assert.Equal(["origin", "name", "node_id", "server_key", "joined_at"], node.Select(p => p.Key));
        Assert.Equal((stub.Origin, "box", r.NodeId, stub.ServerKey.ExportSubjectPublicKeyInfoPem() + "\n", "2026-03-01T10:00:00Z"),
            (JsonRead.Str(node["origin"]), JsonRead.Str(node["name"]), JsonRead.Str(node["node_id"]), JsonRead.Str(node["server_key"]),
                JsonRead.Str(node["joined_at"])));
        var status = Read("status.json");
        Assert.Equal(("approved", "2026-03-01T10:00:00Z"), (JsonRead.Str(status["status"]), JsonRead.Str(status["last_ok_at"])));
        Assert.Null(status["last_error"]);
        var request = Assert.Single(stub.Requests);
        Assert.Equal(("/node/v2/pair", "2"), (request.Path, request.Headers["x-aiflow-protocol"]));
        // the code itself is neither sent nor kept
        var plain = code.Replace("-", string.Empty, StringComparison.Ordinal);
        foreach (var text in Files().Append(request.Body))
        {
            Assert.DoesNotContain(plain, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(code, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Next_join_keeps_the_key_seq_and_last_state()
    {
        await using var stub = await NodeServerStub.StartAsync();
        var first = Join(stub);
        NodeFiles.SaveStatus(new JsonObject { ["seq"] = 41, ["last_state_at"] = "2026-03-01T09:00:00Z" });

        var r = Join(stub);

        Assert.Equal((true, first.NodeId), (r.Joined, r.NodeId));
        var status = Read("status.json");
        Assert.Equal((41L, "2026-03-01T09:00:00Z", "approved"),
            (JsonRead.Int(status["seq"]), JsonRead.Str(status["last_state_at"]), JsonRead.Str(status["status"])));
    }

    [Fact]
    public async Task Revoked_key_is_replaced_with_the_same_code()
    {
        await using var stub = await NodeServerStub.StartAsync();
        var first = Join(stub);
        stub.Nodes[first.NodeId].Status = "revoked";

        var r = Join(stub);

        Assert.True(r.Joined, r.Message);
        Assert.NotEqual(first.NodeId, r.NodeId);
        Assert.Equal(r.NodeId, NodeIdentity.KeyId());
    }

    [Fact]
    public async Task New_key_makes_another_node()
    {
        await using var stub = await NodeServerStub.StartAsync();
        var first = Join(stub);

        var r = Join(stub, fresh: true);

        Assert.NotEqual(first.NodeId, r.NodeId);
        Assert.Equal(2, stub.Nodes.Count);
    }

    [Fact]
    public async Task Lost_answer_is_asked_for_again()
    {
        await using var stub = await NodeServerStub.StartAsync();
        stub.LoseAnswers = 1;

        var r = Join(stub);

        Assert.True(r.Joined, r.Message);
        Assert.Equal(r.NodeId, Assert.Single(stub.Nodes.Keys));
        Assert.Equal(2, stub.Requests.Count);
    }

    /// <summary>Each answer that the server of the code did not give or that refuses the join, and its reason.</summary>
    public static TheoryData<int, string?, string> Refusals() => new()
    {
        { 403, "revoked", "HTTP 403: revoked x" },
        { 403, "wrong_origin", "HTTP 403: wrong_origin x" },
        { 403, "invalid_code", "код неизвестен, использован или истёк: возьмите новый в панели сервера" },
        { 404, null, "сервер не знает этого способа подключения: сначала обновите сервер" },
        { 429, "rate_limited", "HTTP 429: rate_limited x" },
        { 200, null, "ответ пришёл не от сервера, который выдал код: подключение не выполнено" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Unproven_answer_leaves_the_working_connection_as_it_is(int status, string? error, string reason)
    {
        await using var work = await NodeServerStub.StartAsync();
        await using var stub = await NodeServerStub.StartAsync();
        Join(work);
        var before = Files();
        stub.Forge = (_, _) => (status, new JsonObject { ["error"] = error, ["message"] = "x", ["mac"] = new string('A', 43) });

        var r = Join(stub);

        Assert.False(r.Joined);
        Assert.Equal("вход не выполнен: " + reason, r.Message);
        Assert.Equal(before, Files());
        Assert.Single(stub.Requests); // a forged "revoked" makes no second key
    }

    [Fact]
    public async Task Relay_that_puts_its_own_server_key_in_is_noticed()
    {
        await using var stub = await NodeServerStub.StartAsync();
        using var relay = NodeIdentity.NewKey();
        var code = stub.NewCode();
        stub.Rewrite = answer => answer["server_key"] = NodeIdentity.PublicPem(relay);

        var r = Join(stub, code);

        Assert.False(r.Joined);
        Assert.Contains("не от сервера, который выдал код", r.Message, StringComparison.Ordinal);
        Assert.Empty(Files());
    }

    [Fact]
    public async Task Code_of_another_computer_is_refused_with_the_cause()
    {
        await using var stub = await NodeServerStub.StartAsync();
        var code = stub.NewCode();
        Join(stub, code);

        var r = Join(stub, code, fresh: true);

        Assert.Equal((false, "вход не выполнен: код уже использовал другой компьютер: возьмите новый"), (r.Joined, r.Message));
    }

    [Fact]
    public async Task Wrong_address_is_refused_with_the_cause_and_the_code_stays()
    {
        await using var stub = await NodeServerStub.StartAsync();
        var code = stub.NewCode();

        var wrong = Join(stub.Origin.Replace("127.0.0.1", "localhost", StringComparison.Ordinal), code);

        Assert.False(wrong.Joined);
        Assert.StartsWith("вход не выполнен: у сервера другой адрес, не http://localhost:", wrong.Message, StringComparison.Ordinal);
        Assert.True(Join(stub, code).Joined);
    }

    [Fact]
    public void Unreachable_server_bad_address_and_bad_code_are_errors()
    {
        var code = PairingCode.New();
        var e = Assert.Throws<AiflowError>(() => Join("http://127.0.0.1:1", code));
        Assert.StartsWith("сервер http://127.0.0.1:1 недоступен: ", e.Message, StringComparison.Ordinal);
        Assert.Throws<AiflowError>(() => Join("ftp://x", code));
        foreach (var bad in new[] { null, string.Empty, "1234", code + "0" })
        {
            e = Assert.Throws<AiflowError>(() => Join("http://127.0.0.1:1", bad));
            Assert.StartsWith("нужен код из панели сервера", e.Message, StringComparison.Ordinal);
        }

        Assert.Empty(Files());
    }

    [Fact]
    public void Default_name_is_the_host_name_on_one_line()
    {
        Assert.Equal("my box", NodeCli.DefaultName("  my \n box "));
        Assert.Equal(new string('я', 64), NodeCli.DefaultName(new string('я', 70)));
        Assert.Equal("node", NodeCli.DefaultName(" \t "));
        Assert.NotEmpty(NodeCli.DefaultName(null));
    }
}
