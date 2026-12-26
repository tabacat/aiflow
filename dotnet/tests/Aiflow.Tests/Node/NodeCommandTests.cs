using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.Tests.Node;

/// <summary><c>aiflow node join|status|leave</c> through <see cref="Cli.Run"/>, outside a git repository.</summary>
public sealed class JoinTests : CliCase
{
    public JoinTests()
    {
        RepoRoot = () => throw new AiflowError("not a git repository");
    }

    private string NodeDir => Path.Combine(Env.AiflowHome, "node");

    [Fact]
    public async Task Join_outside_a_repository_connects_with_the_code()
    {
        await using var stub = await NodeServerStub.StartAsync();

        var (code, output, err) = Run("node", "join", stub.Origin, "--code", stub.NewCode(), "--name", "box");

        Assert.Equal((0, string.Empty), (code, err));
        var lines = output.Split('\n');
        Assert.Matches("^node_id: [A-Za-z0-9_-]{43}$", lines[0]);
        var nid = lines[0]["node_id: ".Length..];
        Assert.Equal($"fingerprint: {nid[..4]} {nid[4..8]} {nid[8..12]} {nid[12..16]} {nid[16..20]}", lines[1]);
        Assert.Equal("компьютер подключён к серверу", lines[2]);
        Assert.True(File.Exists(Path.Combine(NodeDir, "node.json")));
        Assert.True(File.Exists(Path.Combine(NodeDir, "key.pem")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(NodeDir, "key.pem")));
        }

        var (_, json, _) = Run("node", "status", "--json");
        var s = (JsonObject)JsonNode.Parse(json)!;
        Assert.Equal((nid, stub.Origin, "box", "approved"),
            (JsonRead.Str(s["node_id"]), JsonRead.Str(s["origin"]), JsonRead.Str(s["name"]), JsonRead.Str(s["status"])));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\nmore\n")]
    [InlineData("")]
    public async Task Code_comes_from_the_first_line_of_stdin(string rest)
    {
        await using var stub = await NodeServerStub.StartAsync();

        var (code, _, err) = RunWithInput(stub.NewCode() + rest, "node", "join", stub.Origin);

        Assert.Equal((0, string.Empty), (code, err));
        Assert.Single(stub.Nodes);
    }

    [Fact]
    public async Task Join_without_a_code_or_with_a_used_one_fails()
    {
        await using var stub = await NodeServerStub.StartAsync();

        var (missing, _, err) = Run("node", "join", stub.Origin);

        Assert.Equal(1, missing);
        Assert.StartsWith("aiflow: нужен код из панели сервера", err, StringComparison.Ordinal);
        Assert.Empty(stub.Requests);

        var code = stub.NewCode();
        Run("node", "join", stub.Origin, "--code", code);
        var (used, output, refusal) = Run("node", "join", stub.Origin, "--new-key", "--code", code);

        Assert.Equal((2, string.Empty), (used, output));
        Assert.Equal("вход не выполнен: код уже использовал другой компьютер: возьмите новый\n", refusal);
    }

    [Fact]
    public async Task New_key_and_leave()
    {
        await using var stub = await NodeServerStub.StartAsync();
        Run("node", "join", stub.Origin, "--code", stub.NewCode());

        Assert.Equal(0, Run("node", "join", stub.Origin, "--new-key", "--code", stub.NewCode()).Code);
        Assert.Equal(2, stub.Nodes.Count);

        var (code, output, _) = Run("node", "leave");
        Assert.Equal(0, code);
        Assert.Equal("нода вышла из сервера: ключ и настройки удалены\n", output);
        Assert.False(File.Exists(Path.Combine(NodeDir, "key.pem")));
        Assert.Equal("not_joined", JsonRead.Str(JsonNode.Parse(Run("node", "status", "--json").Out)!["status"]));
    }

    [Fact]
    public void Bad_address_is_an_error_of_aiflow()
    {
        var (code, _, err) = Run("node", "join", "http://hub.example");

        Assert.Equal(1, code);
        Assert.StartsWith("aiflow: адрес сервера: http — только для этой машины", err, StringComparison.Ordinal);
        Assert.False(Directory.Exists(NodeDir) && File.Exists(Path.Combine(NodeDir, "node.json")));
    }
}

/// <summary><c>aiflow node status</c> and the node line of <c>aiflow status</c>.</summary>
public sealed class StatusTests : CliCase
{
    private string NodeDir => Path.Combine(Env.AiflowHome, "node");

    private void Joined(string status, JsonObject? extra = null, string? serverKey = "pem")
    {
        Directory.CreateDirectory(NodeDir);
        AiflowJson.Write(Path.Combine(NodeDir, "node.json"), new JsonObject
        {
            ["origin"] = "https://hub.example",
            ["name"] = "box",
            ["node_id"] = "abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG",
            ["server_key"] = serverKey,
            ["joined_at"] = "2026-03-01T09:00:00Z",
        });
        var st = new JsonObject
        {
            ["node_id"] = "abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG",
            ["status"] = status,
            ["last_ok_at"] = "2026-03-01T09:30:00Z",
            ["seq"] = 12,
        };
        foreach (var (k, v) in extra ?? [])
        {
            st[k] = v?.DeepClone();
        }

        AiflowJson.Write(Path.Combine(NodeDir, "status.json"), st);
    }

    [Fact]
    public void Status_json_has_every_field()
    {
        Joined("approved");
        AiflowJson.Write(Path.Combine(NodeDir, "passes.json"),
            new JsonObject { ["passes"] = 4, ["started_at"] = "x", ["pid"] = 1, ["last_pass_at"] = "2026-03-01T09:59:00Z" });

        var (code, output, _) = Run("node", "status", "--json");

        Assert.Equal(0, code);
        var s = (JsonObject)JsonNode.Parse(output)!;
        Assert.Equal(
            ["node_id", "origin", "name", "status", "last_ok_at", "last_error", "last_state_at", "seq", "last_pass_at", "passes", "service_running", "chats"],
            s.Select(p => p.Key));
        Assert.Equal(("approved", 12L, 4L, "2026-03-01T09:59:00Z", false),
            (JsonRead.Str(s["status"]), JsonRead.Int(s["seq"]), JsonRead.Int(s["passes"]), JsonRead.Str(s["last_pass_at"]), (bool)s["service_running"]!));
        Assert.StartsWith("{\n  \"node_id\": ", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Status_text_lists_the_fields_and_the_error()
    {
        Joined("approved", new JsonObject { ["last_error"] = new JsonObject { ["at"] = "2026-03-01T09:45:00Z", ["message"] = "HTTP 502" } });

        var (_, output, _) = Run("node", "status");

        Assert.Equal(
            "сервер https://hub.example: подключена: ошибка — HTTP 502\n"
            + "  node_id: abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG\n"
            + "  name: box\n"
            + "  last_ok_at: 2026-03-01T09:30:00Z\n"
            + "  last_state_at: None\n"
            + "  seq: 12\n"
            + "  last_pass_at: None\n"
            + "  passes: 0\n"
            + "  service_running: False\n"
            + "  chats: connecting\n"
            + "  last_error: 2026-03-01T09:45:00Z HTTP 502\n",
            output);
    }

    [Fact]
    public void Status_of_a_node_of_an_earlier_version_asks_for_a_new_connection()
    {
        Joined("approved", new JsonObject { ["last_error"] = new JsonObject { ["at"] = "2026-03-01T09:45:00Z", ["message"] = "HTTP 426" } }, serverKey: null);

        var (code, output, _) = Run("node", "status");

        Assert.Equal(0, code);
        Assert.StartsWith("сервер https://hub.example: подключите заново с кодом из панели сервера\n", output, StringComparison.Ordinal);
        Assert.Equal("outdated", JsonRead.Str(JsonNode.Parse(Run("node", "status", "--json").Out)!["status"]));
        SetLang("en");
        Assert.StartsWith("server https://hub.example: connect again with a code from the panel of the server\n", Run("node", "status").Out, StringComparison.Ordinal);
    }

    [Fact]
    public void Status_of_a_machine_that_never_joined()
    {
        var (code, output, _) = Run("node", "status");

        Assert.Equal(0, code);
        Assert.StartsWith("не в сервере: aiflow node join <адрес> --code <код>\n  node_id: None\n", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Aiflow_status_prints_the_node_line_only_when_joined()
    {
        Assert.DoesNotContain("сервер https://", Run("status").Out, StringComparison.Ordinal);

        Joined("revoked");

        Assert.Contains("сервер https://hub.example: отозвана сервером\n", Run("status").Out, StringComparison.Ordinal);
    }
}
