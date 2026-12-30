using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Aiflow.Plugin;
using Aiflow.Plugin.Tab;

namespace Aiflow.PluginHost.Tests;

/// <summary>The web server of a tab in this process, with a page of its own and a handler that each test gives.</summary>
public sealed class TabServerTests : IAsyncLifetime
{
    private const string Token = "0123456789abcdef";

    private readonly Packages _packages = new();
    private readonly TabHandler _handler = new();
    private readonly MemoryLog _log = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false });
    private readonly ConcurrentQueue<TabRequest> _asked = new();
    private TabServer _server = null!;

    private string Own => $"http://localhost:{_server.Port}";

    public async Task InitializeAsync()
    {
        Write("tab/index.html", "<!doctype html><title>Acme</title>");
        Write("tab/lib/board.js", "export {};");
        Write("tab/data.acme", "1");
        Write("tab/takt.js", "of the package");
        Write("tab/aiflow.js", "of the package");
        Write("plugin.json", "{}");
        _handler.OnRequest((request, _) =>
        {
            _asked.Enqueue(request);
            return Task.FromResult(TabResponse.Json(new { Done = true }, 201));
        });
        _server = await TabServer.StartAsync(_packages.Dir, Token, _handler, _log, _stopping.Token);
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _http.Dispose();
        _stopping.Dispose();
        _packages.Dispose();
    }

    private void Write(string name, string text)
    {
        var path = Path.Combine(_packages.Dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private async Task<HttpResponseMessage> AskAsync(string path, HttpMethod? method = null, string token = Token, string? host = null, string? origin = null,
        string? site = null, HttpContent? body = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, $"http://127.0.0.1:{_server.Port}/{token}/{path}") { Content = body };
        request.Headers.Host = host ?? $"localhost:{_server.Port}";
        foreach (var (name, value) in new[] { ("Origin", origin), ("Sec-Fetch-Site", site) })
        {
            if (value is not null)
            {
                request.Headers.Add(name, value);
            }
        }

        return await _http.SendAsync(request);
    }

    /// <summary>The path as it is: an HTTP client resolves <c>..</c> by itself.</summary>
    private async Task<string> RawAsync(string path)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _server.Port);
        await using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: localhost:{_server.Port}\r\nConnection: close\r\n\r\n"));
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    [Theory]
    [InlineData("", "text/html; charset=utf-8", "<title>Acme")]
    [InlineData("index.html", "text/html; charset=utf-8", "<title>Acme")]
    [InlineData("lib/board.js", "text/javascript; charset=utf-8", "export {}")]
    [InlineData("data.acme", "application/octet-stream", "1")]
    [InlineData("takt.js", "text/javascript; charset=utf-8", "takt:ready")]
    [InlineData("takt.css", "text/css; charset=utf-8", "--takt-ink")]
    [InlineData("aiflow.js", "text/javascript; charset=utf-8", "takt:ready")]
    [InlineData("aiflow.css", "text/css; charset=utf-8", "--takt-ink")]
    public async Task Gives_the_page_and_the_files_of_takt(string path, string type, string text)
    {
        using var answer = await AskAsync(path);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal(type, answer.Content.Headers.ContentType!.ToString());
        Assert.Contains(text, await answer.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("frame-ancestors http://127.0.0.1:*", Assert.Single(answer.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("no-store", answer.Headers.CacheControl!.ToString());
        Assert.Empty(_asked);
    }

    [Theory]
    [InlineData("takt.js")]
    [InlineData("aiflow.js")]
    public async Task Bridge_script_exposes_takt_and_legacy_aiflow_aliases(string path)
    {
        using var answer = await AskAsync(path);
        var script = await answer.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("window.takt", script, StringComparison.Ordinal);
        Assert.Contains("window.aiflow", script, StringComparison.Ordinal);
        Assert.Contains("--takt-", script, StringComparison.Ordinal);
        Assert.Contains("--aiflow-", script, StringComparison.Ordinal);
        Assert.Contains("takt:look", script, StringComparison.Ordinal);
        Assert.Contains("aiflow:look", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("nothing.js")]
    [InlineData("lib")]
    [InlineData("../plugin.json")]
    [InlineData("%2e%2e/plugin.json")]
    [InlineData("..%2fplugin.json")]
    [InlineData("..%5cplugin.json")]
    [InlineData("lib/..%5c..%5cplugin.json")]
    [InlineData("/etc/hosts")]
    [InlineData("C:/Windows/win.ini")]
    public async Task Gives_nothing_outside_of_the_page(string path) =>
        Assert.StartsWith("HTTP/1.1 404", await RawAsync($"/{Token}/{path}"), StringComparison.Ordinal);

    [Fact]
    public async Task A_file_is_only_read()
    {
        using var head = await AskAsync("index.html", HttpMethod.Head);
        Assert.Equal((HttpStatusCode.OK, 34L), (head.StatusCode, head.Content.Headers.ContentLength));
        using var post = await AskAsync("index.html", HttpMethod.Post, origin: Own);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
    }

    [Fact]
    public async Task The_plugin_gets_the_request_and_its_answer_goes_back()
    {
        using var body = new StringContent("""{"name":"Идея"}""", Encoding.UTF8, "application/json");

        using var answer = await AskAsync("api/items/a%20b?q=%D0%B0&q=2&empty", HttpMethod.Put, origin: Own, site: "same-origin", body: body);

        Assert.Equal((HttpStatusCode.Created, """{"done":true}"""), (answer.StatusCode, await answer.Content.ReadAsStringAsync()));
        Assert.Equal("application/json", answer.Content.Headers.ContentType!.ToString());
        var request = Assert.Single(_asked);
        Assert.Equal(("PUT", "items/a b", "application/json; charset=utf-8"), (request.Method, request.Path, request.ContentType));
        Assert.Equal(("2", ""), (request.Query["q"], request.Query["empty"]));
        Assert.Equal("Идея", request.Json<Dictionary<string, string>>()!["name"]);
    }

    [Theory]
    [InlineData("a wrong token", 404)]
    [InlineData("a wrong host", 403)]
    [InlineData("the address of the panel", 403)]
    [InlineData("a foreign origin", 403)]
    [InlineData("a foreign origin of a GET", 403)]
    [InlineData("an opaque origin", 403)]
    [InlineData("a POST without an origin", 403)]
    [InlineData("a foreign site", 403)]
    [InlineData("the same site from another port", 403)]
    public async Task What_does_not_come_from_the_page_does_not_reach_the_plugin(string what, int status)
    {
        using var answer = await (what switch
        {
            "a wrong token" => AskAsync("api/", token: "0123456789abcdee"),
            "a wrong host" => AskAsync("api/", host: $"acme.example:{_server.Port}"),
            "the address of the panel" => AskAsync("api/", host: $"127.0.0.1:{_server.Port}"),
            "a foreign origin" => AskAsync("api/", HttpMethod.Post, origin: "https://acme.example"),
            "a foreign origin of a GET" => AskAsync("api/", origin: "http://localhost:1"),
            "an opaque origin" => AskAsync("api/", HttpMethod.Post, origin: "null"),
            "a POST without an origin" => AskAsync("api/", HttpMethod.Post),
            "a foreign site" => AskAsync("api/", site: "cross-site"),
            _ => AskAsync("api/", site: "same-site"),
        });

        Assert.Equal(status, (int)answer.StatusCode);
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task The_page_itself_needs_the_token_and_the_host_too()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await AskAsync("", token: "acme")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AskAsync("", host: "acme.example")).StatusCode);
        Assert.StartsWith("HTTP/1.1 404", await RawAsync("/"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_body_has_a_limit_in_both_directions()
    {
        using var exact = new ByteArrayContent(new byte[TabServer.MaxBody]);
        Assert.Equal(HttpStatusCode.Created, (await AskAsync("api/", HttpMethod.Post, origin: Own, body: exact)).StatusCode);
        Assert.Equal(TabServer.MaxBody, Assert.Single(_asked).Body.Length);

        using var large = new ByteArrayContent(new byte[TabServer.MaxBody + 1]);
        try
        {
            using var refused = await AskAsync("api/", HttpMethod.Post, origin: Own, body: large);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
        }
        catch (HttpRequestException)
        {
            // the server closes the connection while the client still sends
        }

        Assert.Single(_asked);

        _handler.OnRequest((_, _) => Task.FromResult(new TabResponse { Body = new byte[TabServer.MaxBody + 1] }));
        Assert.Equal(HttpStatusCode.InternalServerError, (await AskAsync("api/")).StatusCode);
    }

    [Fact]
    public async Task A_failure_goes_to_the_log_and_not_to_the_page()
    {
        _handler.OnRequest((_, _) => throw new InvalidOperationException("the board is closed"));

        using var answer = await AskAsync("api/items");

        Assert.Equal((HttpStatusCode.InternalServerError, string.Empty), (answer.StatusCode, await answer.Content.ReadAsStringAsync()));
        Assert.Contains("the board is closed", Assert.Single(_log.Errors), StringComparison.Ordinal);
        Assert.Contains("api/items", _log.Errors.First(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await AskAsync("")).StatusCode);
    }

    [Fact]
    public async Task A_page_without_a_handler_gets_not_found()
    {
        await using var server = await TabServer.StartAsync(_packages.Dir, Token, new TabHandler(), _log, default);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/{Token}/api/items");
        request.Headers.Host = $"localhost:{server.Port}";

        using var answer = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
    }

    /// <summary>The stop does not wait for a handler that never ends, and a handler that listens is told.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_stop_waits_for_no_request(bool listens)
    {
        var started = new TaskCompletionSource();
        _handler.OnRequest(async (_, cancellation) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, listens ? cancellation : CancellationToken.None);
            return TabResponse.NotFound();
        });
        var asked = AskAsync("api/");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var watch = Stopwatch.StartNew();

        await _stopping.CancelAsync();
        await _server.DisposeAsync();

        // without its own limit the stop takes the 30 seconds of the host; a busy CI machine needs far more than the half second
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(25));
        await Task.WhenAny(asked); // it is answered or cut
        await Assert.ThrowsAsync<HttpRequestException>(() => AskAsync(""));
        Assert.Empty(_log.Errors);
    }

    private sealed class MemoryLog : IPluginLog
    {
        public ConcurrentQueue<string> Errors { get; } = new();

        public void Info(string message)
        {
        }

        public void Warning(string message)
        {
        }

        public void Error(string message, Exception? exception = null) => Errors.Enqueue($"{message} {exception}");
    }
}
