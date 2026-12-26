using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Server.Chats;
using Aiflow.Server.Nodes;
using Aiflow.Server.Tests.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Aiflow.Server.Tests.Chats;

/// <summary>The files of a message on the hub: who can upload and read them, how long they stay, and what the commands keep of them.</summary>
public sealed class ChatFileTests : ChatCase
{
    private const string Name = "salary report.png";
    private const string Content = "bytes of the salary report";

    private static readonly byte[] Data = Encoding.UTF8.GetBytes(Content);

    // every file that waits on the disk of the hub
    private string[] Waiting()
    {
        var root = Path.Combine(Host.DataDir, "files");
        return Directory.Exists(root)
            ? [.. Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))]
            : [];
    }

    private string Stored() => Host.WithDb(db => string.Join(
        '\n',
        db.Commands.AsEnumerable().Select(c => c.Payload + c.Result).Concat(db.Audit.AsEnumerable().Select(a => a.Details))));

    private async Task<Reply> UploadAsync(byte[] data, string? project = null, HttpClient? user = null)
    {
        using var body = new ByteArrayContent(data);
        var response = await (user ?? User).PostAsync("/api/files?project=" + Uri.EscapeDataString(project ?? Project), body);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    private async Task<string> UploadedAsync(byte[]? data = null)
    {
        var reply = await UploadAsync(data ?? Data);
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        return reply.Json.GetProperty("file").GetString()!;
    }

    private Task<Reply> ReadAsync(string id, string? token = null) => Host.NodeSendAsync(HttpMethod.Post, "/files/" + id, token ?? Token, []);

    private Task<Reply> TakenAsync(string id, string? token = null) =>
        Host.NodeSendAsync(HttpMethod.Post, $"/files/{id}/taken", token ?? Token, []);

    private static JsonArray Files(params string[] ids) =>
        new([.. ids.Select(id => (JsonNode)new JsonObject { ["id"] = id, ["name"] = Name })]);

    private Task<Reply> SendAsync(JsonNode? files, string? project = null) => NodeTestHost.ActionAsync(User, new JsonObject
    {
        ["project"] = project ?? Project,
        ["action"] = "session_send",
        ["value"] = new JsonObject { ["sid"] = Sid, ["text"] = "look", ["files"] = files },
    });

    private async Task<string> QueuedAsync(params string[] ids)
    {
        var reply = await SendAsync(Files(ids));
        Assert.Equal(HttpStatusCode.Accepted, reply.Status);
        return reply.Json.GetProperty("command").GetString()!;
    }

    private Task CleanupAsync() => Host.App.Services.GetRequiredService<NodeCleanupService>().RunOnceAsync();

    [Fact]
    public async Task An_upload_needs_a_user_the_token_and_a_project_with_chats()
    {
        using var stranger = Host.HttpsClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await UploadAsync(Data, user: stranger)).Status);
        using var noToken = await Host.UserAsync(antiforgery: false);
        var refused = await UploadAsync(Data, user: noToken);
        Assert.Equal((HttpStatusCode.BadRequest, "antiforgery"), (refused.Status, refused.Error));

        foreach (var project in new[] { Node.NodeId + "/0123456789", "x/" + Key, Node.NodeId + "/../..", string.Empty })
        {
            var reply = await UploadAsync(Data, project);
            Assert.Equal((project, HttpStatusCode.NotFound, "unknown_project"), (project, reply.Status, reply.Error));
        }

        await StateAsync(2, chats: false);
        var off = await UploadAsync(Data);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "chats_off"), (off.Status, off.Error));
        Assert.Empty(Waiting());
    }

    [Fact]
    public async Task Ten_megabytes_fit_and_one_byte_more_does_not()
    {
        var full = new byte[10 * 1024 * 1024];
        full[^1] = 7;
        var id = await UploadedAsync(full);
        Assert.Equal(full, (await ReadAsync(id)).Bytes);

        var over = await UploadAsync(new byte[full.Length + 1]);
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "too_large"), (over.Status, over.Error));

        // without a length the hub counts what it reads
        using var body = new StreamContent(new Endless(full.Length + 1));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/files?project=" + Uri.EscapeDataString(Project)) { Content = body };
        request.Headers.TransferEncodingChunked = true;
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await User.SendAsync(request)).StatusCode);
        Assert.Single(Waiting());
    }

    [Fact]
    public async Task A_full_store_takes_nothing_until_there_is_room()
    {
        Limits.MaxStored = 2 * Data.Length;
        var first = await UploadedAsync();
        await UploadedAsync();

        var full = await UploadAsync(Data);
        Assert.Equal((HttpStatusCode.InsufficientStorage, "storage_full"), (full.Status, full.Error));

        await TakenAsync(first);
        await UploadedAsync();
        Host.Time.Advance(TimeSpan.FromMinutes(31)); // the old files give their room without a cleanup
        await UploadedAsync();
        Assert.Single(Waiting());
    }

    [Fact]
    public async Task A_file_is_read_again_until_it_is_taken_and_an_empty_one_is_a_file()
    {
        var (id, empty) = (await UploadedAsync(), await UploadedAsync([]));

        Assert.Equal(Data, (await ReadAsync(id)).Bytes);
        Assert.Equal(Data, (await ReadAsync(id)).Bytes);
        Assert.Equal((HttpStatusCode.OK, 0), ((await ReadAsync(empty)).Status, (await ReadAsync(empty)).Bytes.Length));

        for (var i = 0; i < 2; i++)
        {
            var taken = await TakenAsync(id);
            Assert.Equal(HttpStatusCode.OK, taken.Status);
            ProtocolSchemas.AssertValid("accepted.response", taken.Body);
        }

        var gone = await ReadAsync(id);
        Assert.Equal((HttpStatusCode.NotFound, "not_found"), (gone.Status, gone.Error));
        Assert.Equal([$"{Project}/{empty}"], Waiting());
    }

    [Fact]
    public async Task A_file_belongs_to_one_node_and_one_project()
    {
        const string other = "aaaaaaaaaa";
        await Host.PutStateAsync(Token, new
        {
            seq = 2,
            projects = new[] { new { key = Key, title = "a", chats = true }, new { key = other, title = "b", chats = true } },
        });
        using var foreign = new TestNode("other");
        var foreignToken = await Host.ApprovedTokenAsync(foreign);
        await Host.PutStateAsync(foreignToken, new { seq = 1, projects = new[] { new { key = Key, title = "a", chats = true } } });
        var id = await UploadedAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await ReadAsync(id, foreignToken)).Status);
        Assert.Equal(HttpStatusCode.OK, (await TakenAsync(id, foreignToken)).Status);
        foreach (var project in new[] { $"{Node.NodeId}/{other}", $"{foreign.NodeId}/{Key}" })
        {
            var reply = await SendAsync(Files(id), project);
            Assert.Equal((HttpStatusCode.Gone, "file_gone"), (reply.Status, reply.Error));
        }

        Assert.Equal(0, Host.WithDb(db => db.Commands.Count()));
        Assert.Equal(Data, (await ReadAsync(id)).Bytes);
    }

    [Theory]
    [InlineData("aiflow.db")]
    [InlineData("..%2F..%2F..%2Faiflow.db")]
    [InlineData("%2E%2E%5C%2E%2E%5C%2E%2E%5Caiflow.db")]
    public async Task An_id_of_another_form_never_reaches_the_disk(string id)
    {
        await UploadedAsync();
        var files = Host.App.Services.GetRequiredService<ChatFiles>();
        var plain = Uri.UnescapeDataString(id);

        Assert.Null(await files.ReadAsync(Node.NodeId, plain));
        files.Taken(Node.NodeId, plain);
        files.Remove(Node.NodeId, Key, [plain]);

        Assert.True(File.Exists(Path.Combine(Host.DataDir, "aiflow.db")));
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(Files(plain))).Status);
    }

    [Fact]
    public async Task A_file_lives_half_an_hour_from_the_upload_and_again_from_its_command()
    {
        var (sent, left) = (await UploadedAsync(), await UploadedAsync());
        Host.Time.Advance(TimeSpan.FromMinutes(29));
        Token = await Host.OpenSessionAsync(Node);
        await StateAsync(5, chats: true);
        await QueuedAsync(sent);
        Host.Time.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal(HttpStatusCode.NotFound, (await ReadAsync(left)).Status); // also before the cleanup
        Assert.Equal(HttpStatusCode.Gone, (await SendAsync(Files(left))).Status);
        Assert.Equal(Data, (await ReadAsync(sent)).Bytes);
        await CleanupAsync();
        Assert.Equal([$"{Project}/{sent}"], Waiting());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_final_command_takes_its_files_and_leaves_no_name_and_no_content(bool ok)
    {
        var (a, b, other) = (await UploadedAsync(), await UploadedAsync(), await UploadedAsync());
        var command = await QueuedAsync(a, b);
        Assert.Contains(Name, Stored(), StringComparison.Ordinal); // the node still has to get it

        var poll = await Host.PollAsync(Token);
        ProtocolSchemas.AssertValid("commands.response", poll.Body);
        var delivered = Assert.Single(poll.Json.GetProperty("commands").EnumerateArray()).GetProperty("value").GetProperty("files");
        Assert.Equal([(a, Name), (b, Name)], delivered.EnumerateArray().Select(f => (f.GetProperty("id").GetString()!, f.GetProperty("name").GetString()!)));
        Assert.Equal(3, Waiting().Length);

        await Host.PostResultAsync(Token, command, ok
            ? new { ok = true, data = new { sid = Sid } }
            : new { ok = false, error = "file 2 of 2 did not come from the server: the message was not sent" });

        Assert.Equal([$"{Project}/{other}"], Waiting());
        Assert.DoesNotContain(Name, Stored(), StringComparison.Ordinal);
        Assert.DoesNotContain(Content, Stored(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_expired_command_takes_its_files_too()
    {
        await QueuedAsync(await UploadedAsync());

        Host.Time.Advance(TimeSpan.FromMinutes(11));
        await CleanupAsync();

        Assert.Empty(Waiting());
        Assert.DoesNotContain(Name, Stored(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_revoked_node_loses_its_files()
    {
        await UploadedAsync();

        Assert.True(await Host.WithRegistryAsync(r => r.RevokeAsync(Node.NodeId, "alice")));

        Assert.Empty(Waiting());
    }

    [Fact]
    public async Task Files_of_a_wrong_form_make_no_command()
    {
        var id = await UploadedAsync();
        JsonObject Item(string field, JsonNode? value)
        {
            var item = (JsonObject)Files(id)[0]!.DeepClone();
            item[field] = value;
            return item;
        }

        JsonNode[] wrong =
        [
            "a.png",
            new JsonObject { ["id"] = id, ["name"] = Name },
            new JsonArray("a.png"),
            new JsonArray(new JsonObject { ["id"] = id }),
            new JsonArray(new JsonObject { ["name"] = Name, ["data"] = "AAAA" }),
            new JsonArray(Item("data", "AAAA")),
            new JsonArray(Item("id", "short")),
            new JsonArray(Item("name", string.Empty)),
            new JsonArray(Item("name", new string('a', 256))),
            new JsonArray(Item("name", 5)),
            Files([.. Enumerable.Repeat(id, 21)]),
        ];
        foreach (var files in wrong)
        {
            var text = files.ToJsonString();
            var reply = await SendAsync(files);
            Assert.Equal((text, HttpStatusCode.BadRequest, "bad_request"), (text, reply.Status, reply.Error));
        }

        var gone = await SendAsync(Files(id, NodeKey.NewSecret()));
        Assert.Equal((HttpStatusCode.Gone, "file_gone"), (gone.Status, gone.Error));
        Assert.Equal(0, Host.WithDb(db => db.Commands.Count()));
        Assert.DoesNotContain(Name, Stored(), StringComparison.Ordinal); // a refusal is in the audit

        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(new JsonArray())).Status);
        await QueuedAsync([.. Enumerable.Repeat(id, 20)]);
    }

    // zeros without a length that the client could announce
    private sealed class Endless(long left) : Stream
    {
        private long _left = left;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(_left, count);
            Array.Clear(buffer, offset, n);
            _left -= n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
