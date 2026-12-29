using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Plugin.Cli;

namespace CliOpencode;

/// <summary>
/// Pure-C# <see cref="ISessionAdapter"/> for opencode 1.x and 2.x (<c>opencode serve</c> HTTP + SSE).
/// </summary>
public sealed partial class OpencodeSessionAdapter : ISessionAdapter
{
    private const int ServerStartTimeoutMs = 60_000;
    private const int PasswordGraceMs = 1500;
    private const int WaitMcpTimeoutMs = 20_000;
    private const int CompactTimeoutMs = 600_000;
    private const string Withdrawn =
        "The question was withdrawn, the user did not answer it: a message came meanwhile and follows. Read it and act on it. " +
        "If you still need the answer after that, ask again.";

    private readonly Func<HttpMessageHandler>? _httpFactory;
    private readonly string? _injectedBaseUrl;
    private readonly string? _injectedPassword;

    private Process? _server;
    private HttpClient? _http;
    private string _baseUrl = string.Empty;
    private string? _password;
    private string _cwd = string.Empty;
    private int _major = 1;
    private string? _model;
    private string? _agent;
    private string? _variant;
    private string? _waitMcp;
    private string _sessionId = string.Empty;
    private IAdapterSink? _sink;
    private CancellationTokenSource? _streamCts;
    private Task? _streamTask;
    private int _window;
    private bool _tellsContext = true;
    private long _sentAt;
    private string? _turnRef;
    private readonly HashSet<string> _copies = new(StringComparer.Ordinal);
    private readonly HashSet<string> _emitted = new(StringComparer.Ordinal);
    private TaskCompletionSource<bool>? _compacting;
    private long _compactSince;
    private bool _closed;

    public OpencodeSessionAdapter()
    {
    }

    internal OpencodeSessionAdapter(string baseUrl, string? password, Func<HttpMessageHandler>? httpFactory = null)
    {
        _injectedBaseUrl = baseUrl.TrimEnd('/');
        _injectedPassword = password;
        _httpFactory = httpFactory;
    }

    public async Task<AdapterOpened> OpenAsync(AdapterOpenRequest request, IAdapterSink sink, CancellationToken cancellationToken)
    {
        _sink = sink;
        _cwd = request.Cwd;
        var cfg = request.Config;
        _major = cfg?["major"]?.GetValueKind() == JsonValueKind.Number ? cfg["major"]!.GetValue<int>() : 1;
        _model = ReadStr(cfg?["model"]) ?? ReadStr(request.Launch?["model"]);
        _agent = ReadStr(cfg?["agent"]) ?? ReadStr(request.Launch?["agent"]);
        _variant = ReadStr(cfg?["variant"]) ?? ReadStr(cfg?["effort"]) ?? ReadStr(request.Launch?["effort"]);
        _waitMcp = ReadStr(cfg?["wait_mcp"]);

        if (_injectedBaseUrl is not null)
        {
            _baseUrl = _injectedBaseUrl;
            _password = _injectedPassword;
        }
        else
        {
            var serveArgv = (cfg?["serve_argv"] as JsonArray ?? [])
                .Select(ReadStr)
                .Where(s => s is { Length: > 0 })
                .OfType<string>()
                .ToList();
            if (serveArgv.Count == 0)
            {
                throw new InvalidOperationException("opencode adapter requires serve_argv in adapter_config");
            }

            (_server, _baseUrl, _password) = await StartServeAsync(serveArgv, _cwd, request.Env, _major >= 2, cancellationToken).ConfigureAwait(false);
        }

        var handler = _httpFactory?.Invoke() ?? new HttpClientHandler();
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        if (!string.IsNullOrEmpty(_password))
        {
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"opencode:{_password}"));
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", basic);
        }

        await LoadWindowAsync(cancellationToken).ConfigureAwait(false);

        if (_major >= 2)
        {
            _sessionId = await OpenV2Async(request.ThreadId, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(_waitMcp))
            {
                await WaitForMcpAsync(_waitMcp, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            _sessionId = await OpenV1Async(request.ThreadId, request.AdapterState, cancellationToken).ConfigureAwait(false);
        }

        _streamCts = new CancellationTokenSource();
        _streamTask = Task.Run(() => StreamLoopAsync(_streamCts.Token), CancellationToken.None);

        return new AdapterOpened
        {
            ThreadId = _sessionId,
            SupportsCompact = true,
            SupportsRewind = _major < 2,
            SupportsContextUsage = true,
            TurnRef = _turnRef,
        };
    }

    public async Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken)
    {
        _sentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_major >= 2)
        {
            var body = new JsonObject
            {
                ["text"] = request.Text,
                ["delivery"] = "steer",
            };
            await CallJsonAsync(HttpMethod.Post, $"/api/session/{Uri.EscapeDataString(_sessionId)}/prompt", body, 60_000, cancellationToken).ConfigureAwait(false);
            return "sent";
        }
        else
        {
            var body = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = request.Text }),
            };
            if (ParseModel(_model) is { } m)
            {
                body["model"] = new JsonObject { ["providerID"] = m.Provider, ["modelID"] = m.Model };
            }

            if (!string.IsNullOrEmpty(_agent))
            {
                body["agent"] = _agent;
            }

            if (!string.IsNullOrEmpty(_variant))
            {
                body["variant"] = _variant;
            }

            await CallJsonAsync(HttpMethod.Post, V1Path($"/session/{Uri.EscapeDataString(_sessionId)}/prompt_async"), body, 60_000, cancellationToken).ConfigureAwait(false);
            return "sent";
        }
    }

    public async Task InterruptAsync(CancellationToken cancellationToken)
    {
        var path = _major >= 2
            ? $"/api/session/{Uri.EscapeDataString(_sessionId)}/interrupt"
            : V1Path($"/session/{Uri.EscapeDataString(_sessionId)}/abort");
        await CallJsonAsync(HttpMethod.Post, path, new JsonObject(), 60_000, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReplyAsync(AdapterReplyRequest request, CancellationToken cancellationToken)
    {
        if (_major >= 2)
        {
            if (request.AskKind == "permission")
            {
                var decision = ReadStr(request.Reply) ?? "reject";
                var body = new JsonObject { ["decision"] = decision };
                if (!string.IsNullOrEmpty(request.Text))
                {
                    body["message"] = request.Text;
                }

                await CallJsonAsync(
                    HttpMethod.Post,
                    $"/api/session/{Uri.EscapeDataString(_sessionId)}/permission/{Uri.EscapeDataString(request.AskId)}/reply",
                    body,
                    60_000,
                    cancellationToken).ConfigureAwait(false);
            }
            else if (request.Text == Withdrawn || ReadStr(request.Reply) == "reject")
            {
                await CallJsonAsync(
                    HttpMethod.Delete,
                    $"/api/session/{Uri.EscapeDataString(_sessionId)}/form/{Uri.EscapeDataString(request.AskId)}",
                    null,
                    60_000,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var answer = request.Text is { Length: > 0 } ? JsonValue.Create(request.Text) : request.Reply?.DeepClone();
                await CallJsonAsync(
                    HttpMethod.Post,
                    $"/api/session/{Uri.EscapeDataString(_sessionId)}/form/{Uri.EscapeDataString(request.AskId)}/reply",
                    new JsonObject { ["answer"] = answer },
                    60_000,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            if (request.AskKind == "permission")
            {
                var reply = ReadStr(request.Reply) ?? "reject";
                var body = new JsonObject { ["reply"] = reply };
                if (!string.IsNullOrEmpty(request.Text))
                {
                    body["message"] = request.Text;
                }

                await CallJsonAsync(
                    HttpMethod.Post,
                    V1Path($"/permission/{Uri.EscapeDataString(request.AskId)}/reply"),
                    body,
                    60_000,
                    cancellationToken).ConfigureAwait(false);
            }
            else if (request.Text == Withdrawn || ReadStr(request.Reply) == "reject")
            {
                await CallJsonAsync(
                    HttpMethod.Post,
                    V1Path($"/question/{Uri.EscapeDataString(request.AskId)}/reject"),
                    new JsonObject(),
                    60_000,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var answers = new JsonArray();
                if (request.Text is { Length: > 0 })
                {
                    answers.Add(new JsonArray(request.Text));
                }
                else if (request.Reply is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        answers.Add(new JsonArray(ReadStr(item) ?? string.Empty));
                    }
                }
                else if (ReadStr(request.Reply) is { Length: > 0 } single)
                {
                    answers.Add(new JsonArray(single));
                }

                await CallJsonAsync(
                    HttpMethod.Post,
                    V1Path($"/question/{Uri.EscapeDataString(request.AskId)}/reply"),
                    new JsonObject { ["answers"] = answers },
                    60_000,
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<AdapterCompacted?> CompactAsync(CancellationToken cancellationToken)
    {
        if (_major >= 2)
        {
            _compactSince = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _compacting = tcs;
            try
            {
                var (status, _, body) = await CallRawAsync(
                    HttpMethod.Post,
                    $"/api/session/{Uri.EscapeDataString(_sessionId)}/compact",
                    new JsonObject(),
                    CompactTimeoutMs,
                    cancellationToken).ConfigureAwait(false);
                if (status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                {
                    return new AdapterCompacted { Unsupported = true };
                }

                if ((int)status < 200 || (int)status >= 300)
                {
                    throw new InvalidOperationException($"POST /api/session/{_sessionId}/compact: HTTP {(int)status} {body}");
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(CompactTimeoutMs);
                await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                var ctx = await ContextUsageAsync(cancellationToken).ConfigureAwait(false);
                var after = ctx?["used"]?.GetValueKind() == JsonValueKind.Number ? ctx["used"]!.GetValue<int>() : (int?)null;
                return new AdapterCompacted { After = after };
            }
            finally
            {
                _compacting = null;
            }
        }
        else
        {
            if (ParseModel(_model) is not { } m)
            {
                throw new InvalidOperationException("cannot compact opencode v1 session without a known model");
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _compacting = tcs;
            try
            {
                var (status, _, body) = await CallRawAsync(
                    HttpMethod.Post,
                    V1Path($"/session/{Uri.EscapeDataString(_sessionId)}/summarize"),
                    new JsonObject { ["providerID"] = m.Provider, ["modelID"] = m.Model },
                    CompactTimeoutMs,
                    cancellationToken).ConfigureAwait(false);
                if (status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                {
                    return new AdapterCompacted { Unsupported = true };
                }

                if ((int)status < 200 || (int)status >= 300)
                {
                    throw new InvalidOperationException($"POST /session/{_sessionId}/summarize: HTTP {(int)status} {body}");
                }

                await Task.WhenAny(tcs.Task, Task.Delay(2000, cancellationToken)).ConfigureAwait(false);
                return new AdapterCompacted();
            }
            finally
            {
                _compacting = null;
            }
        }
    }

    public async Task<AdapterRewound?> RewindAsync(AdapterRewindRequest request, CancellationToken cancellationToken)
    {
        if (_major >= 2)
        {
            return new AdapterRewound { ThreadId = request.ThreadId, Rewound = false, Error = "opencode v2 does not support rewind" };
        }

        var res = await CallJsonAsync(
            HttpMethod.Post,
            V1Path($"/session/{Uri.EscapeDataString(request.ThreadId)}/fork"),
            new JsonObject { ["messageID"] = request.Ref },
            60_000,
            cancellationToken).ConfigureAwait(false);
        var forked = ReadStr(res?["id"]);
        if (string.IsNullOrEmpty(forked))
        {
            return new AdapterRewound { ThreadId = request.ThreadId, Rewound = false, Error = "opencode fork returned no session id" };
        }

        _sessionId = forked;
        var msgs = await CallJsonAsync(HttpMethod.Get, V1Path($"/session/{Uri.EscapeDataString(forked)}/message"), null, 60_000, cancellationToken).ConfigureAwait(false) as JsonArray;
        _copies.Clear();
        string? lastCopied = null;
        if (msgs is not null)
        {
            foreach (var item in msgs.OfType<JsonObject>())
            {
                var mid = ReadStr(item["info"]?["id"]) ?? ReadStr(item["id"]);
                if (mid is { Length: > 0 })
                {
                    _copies.Add(mid);
                    lastCopied = mid;
                }
            }
        }

        return new AdapterRewound
        {
            ThreadId = forked,
            Rewound = true,
            State = new JsonObject { ["copied"] = lastCopied },
        };
    }

    public async Task<JsonObject?> ContextUsageAsync(CancellationToken cancellationToken)
    {
        if (_major >= 2)
        {
            if (_tellsContext)
            {
                var (status, node, _) = await CallRawAsync(
                    HttpMethod.Get,
                    $"/api/experimental/session/{Uri.EscapeDataString(_sessionId)}/context/usage?topItems=50&includeText=false",
                    null,
                    30_000,
                    cancellationToken).ConfigureAwait(false);
                if (status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                {
                    _tellsContext = false;
                }
                else if ((int)status >= 200 && (int)status < 300 && node is JsonObject obj)
                {
                    return MapV2ContextUsage(obj);
                }
            }

            var ctxNode = await CallJsonAsync(HttpMethod.Get, $"/api/session/{Uri.EscapeDataString(_sessionId)}/context", null, 30_000, cancellationToken).ConfigureAwait(false);
            return EstimateContext(ctxNode, _window);
        }
        else
        {
            var msgs = await CallJsonAsync(HttpMethod.Get, V1Path($"/session/{Uri.EscapeDataString(_sessionId)}/message"), null, 30_000, cancellationToken).ConfigureAwait(false);
            return EstimateContext(msgs, _window);
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        if (_streamCts is not null)
        {
            await _streamCts.CancelAsync().ConfigureAwait(false);
        }

        if (_streamTask is not null)
        {
            try
            {
                await _streamTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        _http?.Dispose();
        _http = null;

        if (_server is not null)
        {
            try
            {
                if (!_server.HasExited)
                {
                    _server.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
            }

            _server.Dispose();
            _server = null;
        }
    }

    public ValueTask DisposeAsync() => new(CloseAsync(CancellationToken.None));

    private async Task<string> OpenV1Async(string? threadId, JsonObject? adapterState, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(threadId))
        {
            await CallJsonAsync(HttpMethod.Get, V1Path($"/session/{Uri.EscapeDataString(threadId)}"), null, 60_000, ct).ConfigureAwait(false);
            var copied = ReadStr(adapterState?["copied"]);
            if (!string.IsNullOrEmpty(copied))
            {
                var msgs = await CallJsonAsync(HttpMethod.Get, V1Path($"/session/{Uri.EscapeDataString(threadId)}/message"), null, 60_000, ct).ConfigureAwait(false) as JsonArray;
                if (msgs is not null)
                {
                    foreach (var item in msgs.OfType<JsonObject>())
                    {
                        var mid = ReadStr(item["info"]?["id"]) ?? ReadStr(item["id"]);
                        if (mid is { Length: > 0 })
                        {
                            _copies.Add(mid);
                            if (mid == copied)
                            {
                                break;
                            }
                        }
                    }
                }
            }

            return threadId;
        }

        var created = await CallJsonAsync(HttpMethod.Post, V1Path("/session"), new JsonObject(), 60_000, ct).ConfigureAwait(false);
        return ReadStr(created?["id"]) ?? throw new InvalidOperationException("opencode v1 POST /session returned no id");
    }

    private async Task<string> OpenV2Async(string? threadId, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(threadId))
        {
            await CallJsonAsync(HttpMethod.Get, $"/api/session/{Uri.EscapeDataString(threadId)}", null, 60_000, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(_agent))
            {
                await CallJsonAsync(HttpMethod.Post, $"/api/session/{Uri.EscapeDataString(threadId)}/agent", new JsonObject { ["agent"] = _agent }, 60_000, ct).ConfigureAwait(false);
            }

            if (ParseModel(_model) is { } m)
            {
                var modelBody = new JsonObject { ["providerID"] = m.Provider, ["modelID"] = m.Model };
                if (!string.IsNullOrEmpty(_variant))
                {
                    modelBody["variant"] = _variant;
                }

                await CallJsonAsync(HttpMethod.Post, $"/api/session/{Uri.EscapeDataString(threadId)}/model", modelBody, 60_000, ct).ConfigureAwait(false);
            }

            return threadId;
        }

        var body = new JsonObject
        {
            ["location"] = new JsonObject { ["directory"] = _cwd },
        };
        if (ParseModel(_model) is { } parsed)
        {
            var modelObj = new JsonObject { ["providerID"] = parsed.Provider, ["modelID"] = parsed.Model };
            if (!string.IsNullOrEmpty(_variant))
            {
                modelObj["variant"] = _variant;
            }

            body["model"] = modelObj;
        }

        if (!string.IsNullOrEmpty(_agent))
        {
            body["agent"] = _agent;
        }

        var created = await CallJsonAsync(HttpMethod.Post, "/api/session", body, 60_000, ct).ConfigureAwait(false);
        return ReadStr(created?["id"]) ?? throw new InvalidOperationException("opencode v2 POST /api/session returned no id");
    }

    private async Task WaitForMcpAsync(string serverName, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(WaitMcpTimeoutMs);
        var path = $"/api/mcp?location[directory]={Uri.EscapeDataString(_cwd)}";
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            try
            {
                var res = await CallJsonAsync(HttpMethod.Get, path, null, 10_000, ct).ConfigureAwait(false) as JsonObject;
                var entry = res?[serverName] as JsonObject;
                var status = ReadStr(entry?["status"]);
                if (status == "connected")
                {
                    await Task.Delay(300, ct).ConfigureAwait(false);
                    return;
                }

                if (status is { Length: > 0 } && status != "pending")
                {
                    return;
                }
            }
            catch (Exception)
            {
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    private async Task LoadWindowAsync(CancellationToken ct)
    {
        if (ParseModel(_model) is not { } target)
        {
            return;
        }

        try
        {
            if (_major >= 2)
            {
                var res = await CallJsonAsync(HttpMethod.Get, $"/api/model?location[directory]={Uri.EscapeDataString(_cwd)}", null, 15_000, ct).ConfigureAwait(false);
                if (res is JsonArray arr)
                {
                    foreach (var m in arr.OfType<JsonObject>())
                    {
                        if (ReadStr(m["providerID"]) == target.Provider && ReadStr(m["id"]) == target.Model
                            && ReadInt(m["limit"]?["context"]) is > 0 and var w)
                        {
                            _window = w;
                            return;
                        }
                    }
                }
            }
            else
            {
                var res = await CallJsonAsync(HttpMethod.Get, V1Path("/config/providers"), null, 15_000, ct).ConfigureAwait(false) as JsonObject;
                foreach (var p in (res?["providers"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (ReadStr(p["id"]) == target.Provider && p["models"] is JsonObject models
                        && models[target.Model] is JsonObject mObj
                        && ReadInt(mObj["limit"]?["context"]) is > 0 and var w)
                    {
                        _window = w;
                        return;
                    }
                }
            }
        }
        catch (Exception)
        {
        }
    }

    private async Task StreamLoopAsync(CancellationToken ct)
    {
        var path = _major >= 2 ? "/api/event" : V1Path("/event");
        var first = true;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, _baseUrl + path);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                using var res = await _http!.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                res.EnsureSuccessStatusCode();
                if (!first)
                {
                    await ResyncAsync(ct).ConfigureAwait(false);
                }

                first = false;
                await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var dataLines = new List<string>();
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    if (line.Length == 0)
                    {
                        if (dataLines.Count > 0)
                        {
                            var payload = string.Join('\n', dataLines);
                            dataLines.Clear();
                            HandleSseData(payload);
                        }
                    }
                    else if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        var val = line[5..];
                        if (val.StartsWith(' '))
                        {
                            val = val[1..];
                        }

                        dataLines.Add(val);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                _sink?.Reconnecting(e.Message);
            }

            try
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void HandleSseData(string json)
    {
        JsonObject? evt;
        try
        {
            evt = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }

        if (evt is null)
        {
            return;
        }

        if (_major >= 2)
        {
            HandleV2Event(evt);
        }
        else
        {
            HandleV1Event(evt);
        }
    }

    private void HandleV1Event(JsonObject evt)
    {
        var type = ReadStr(evt["type"]);
        var props = evt["properties"] as JsonObject ?? new JsonObject();
        var sid = ReadStr(props["sessionID"]) ?? ReadStr(props["info"]?["sessionID"]) ?? ReadStr(props["part"]?["sessionID"]);
        if (sid is { Length: > 0 } && sid != _sessionId)
        {
            return;
        }

        switch (type)
        {
            case "message.updated":
                {
                    var info = props["info"] as JsonObject;
                    if (ReadStr(info?["role"]) == "user"
                        && ReadStr(info?["id"]) is { Length: > 0 } uid
                        && ReadLong(info?["time"]?["created"]) >= _sentAt)
                    {
                        _turnRef = uid;
                    }

                    break;
                }
            case "message.part.updated":
                if (props["part"] is JsonObject part)
                {
                    EmitV1Part(part);
                }

                break;
            case "session.status":
                {
                    var status = ReadStr(props["status"]?["type"]) ?? ReadStr(props["status"]);
                    if (status == "busy" && _compacting is null)
                    {
                        _sink?.TurnStarted(_turnRef);
                    }
                    else if (status == "idle")
                    {
                        if (_compacting is not null)
                        {
                            _compacting.TrySetResult(true);
                        }
                        else
                        {
                            _sink?.TurnEnded("stop", turnRef: _turnRef);
                        }
                    }

                    break;
                }
            case "session.idle":
                if (_compacting is not null)
                {
                    _compacting.TrySetResult(true);
                }
                else
                {
                    _sink?.TurnEnded("stop", turnRef: _turnRef);
                }

                break;
            case "session.compacted":
                _compacting?.TrySetResult(true);
                break;
            case "session.error":
                {
                    var errName = ReadStr(props["error"]?["name"]);
                    var errMsg = ReadStr(props["error"]?["data"]?["message"]) ?? ReadStr(props["error"]?["message"]) ?? errName ?? "opencode error";
                    if (errName == "MessageAbortedError")
                    {
                        _sink?.TurnEnded("interrupted", turnRef: _turnRef);
                    }
                    else
                    {
                        _sink?.TurnEnded("error", errMsg, turnRef: _turnRef);
                    }

                    break;
                }
            case "permission.asked":
                {
                    var id = ReadStr(props["id"]) ?? string.Empty;
                    var text = ReadStr(props["title"]) ?? ReadStr(props["permission"]) ?? "Permission required";
                    _sink?.Asked(new JsonObject
                    {
                        ["id"] = id,
                        ["kind"] = "permission",
                        ["text"] = text,
                        ["options"] = new JsonArray("once", "always", "reject"),
                    });
                    break;
                }
            case "permission.replied":
                if (ReadStr(props["requestID"]) is { Length: > 0 } pid)
                {
                    _sink?.Answered(pid, ReadStr(props["reply"]) ?? "replied");
                }

                break;
            case "question.asked":
                {
                    var id = ReadStr(props["id"]) ?? string.Empty;
                    var questions = props["questions"] as JsonArray ?? [];
                    _sink?.Asked(new JsonObject
                    {
                        ["id"] = id,
                        ["kind"] = "question",
                        ["text"] = string.Join("\n", questions.OfType<JsonObject>().Select(q => ReadStr(q["question"]) ?? string.Empty).Where(s => s.Length > 0)),
                        ["options"] = new JsonArray(),
                        ["questions"] = questions.DeepClone(),
                    });
                    break;
                }
            case "question.replied":
            case "question.rejected":
                if (ReadStr(props["requestID"]) is { Length: > 0 } qid)
                {
                    _sink?.Answered(qid, type == "question.rejected" ? "cancel" : "replied");
                }

                break;
        }
    }

    private void EmitV1Part(JsonObject part)
    {
        var msgId = ReadStr(part["messageID"]);
        if (msgId is { Length: > 0 } && _copies.Contains(msgId))
        {
            return;
        }

        var partId = ReadStr(part["id"]) ?? Guid.NewGuid().ToString("N");
        var pType = ReadStr(part["type"]);
        switch (pType)
        {
            case "text":
                if (part["time"]?["end"] is not null && ReadStr(part["text"]) is { Length: > 0 } txt && _emitted.Add($"text:{partId}"))
                {
                    _sink?.Part(new JsonObject { ["kind"] = "text", ["id"] = partId, ["text"] = txt });
                }

                break;
            case "reasoning":
                if (part["time"]?["end"] is not null && ReadStr(part["text"]) is { Length: > 0 } rtxt && _emitted.Add($"reasoning:{partId}"))
                {
                    _sink?.Part(new JsonObject { ["kind"] = "reasoning", ["id"] = partId, ["text"] = rtxt });
                }

                break;
            case "tool":
                {
                    var state = part["state"] as JsonObject;
                    var st = ReadStr(state?["status"]);
                    if (st is "running" or "completed" or "error")
                    {
                        var mapped = st == "completed" ? "done" : st;
                        if (_emitted.Add($"tool:{partId}:{mapped}"))
                        {
                            var name = ReadStr(part["tool"]) ?? "tool";
                            _sink?.Part(new JsonObject
                            {
                                ["kind"] = "tool",
                                ["id"] = ReadStr(part["callID"]) ?? partId,
                                ["name"] = name,
                                ["title"] = ReadStr(state?["title"]) ?? name,
                                ["input"] = state?["input"]?.DeepClone() ?? new JsonObject(),
                                ["status"] = mapped,
                                ["output"] = ReadStr(state?["output"]) ?? ReadStr(state?["error"]) ?? string.Empty,
                            });
                        }
                    }

                    break;
                }
            case "step-finish":
                if (_emitted.Add($"usage:{partId}"))
                {
                    EmitUsage(part["tokens"] as JsonObject, part["cost"], partId);
                }

                break;
        }
    }

    private void HandleV2Event(JsonObject evt)
    {
        var type = ReadStr(evt["type"]);
        var data = evt["data"] as JsonObject ?? evt["properties"] as JsonObject ?? evt;
        var sid = ReadStr(data["sessionID"]) ?? ReadStr(data["sessionId"]);
        if (sid is { Length: > 0 } && sid != _sessionId)
        {
            return;
        }

        switch (type)
        {
            case "session.execution.started":
                if (_compacting is null)
                {
                    _sink?.TurnStarted();
                }

                break;
            case "session.execution.succeeded":
                if (_compacting is not null)
                {
                    _compacting.TrySetResult(true);
                }
                else
                {
                    _sink?.TurnEnded("stop");
                }

                break;
            case "session.execution.interrupted":
                if (_compacting is not null)
                {
                    _compacting.TrySetException(new InvalidOperationException("сжатие прервано"));
                }
                else
                {
                    _sink?.TurnEnded("interrupted");
                }

                break;
            case "session.execution.failed":
                {
                    var err = ReadStr(data["error"]?["message"]) ?? ReadStr(data["error"]) ?? "opencode execution failed";
                    if (_compacting is not null)
                    {
                        _compacting.TrySetException(new InvalidOperationException(err));
                    }
                    else
                    {
                        _sink?.TurnEnded("error", err);
                    }

                    break;
                }
            case "session.compaction.ended":
                _compacting?.TrySetResult(true);
                break;
            case "session.compaction.failed":
                _compacting?.TrySetException(new InvalidOperationException(ReadStr(data["error"]) ?? "compaction failed"));
                break;
            case "session.text.ended":
                if (ReadStr(data["text"]) is { Length: > 0 } txt)
                {
                    var id = ReadStr(data["id"]) ?? $"t:{Guid.NewGuid():N}";
                    if (_emitted.Add($"v2text:{id}"))
                    {
                        _sink?.Part(new JsonObject { ["kind"] = "text", ["id"] = id, ["text"] = txt });
                    }
                }

                break;
            case "session.reasoning.ended":
                if (ReadStr(data["text"]) is { Length: > 0 } rtxt)
                {
                    var id = ReadStr(data["id"]) ?? $"r:{Guid.NewGuid():N}";
                    if (_emitted.Add($"v2reason:{id}"))
                    {
                        _sink?.Part(new JsonObject { ["kind"] = "reasoning", ["id"] = id, ["text"] = rtxt });
                    }
                }

                break;
            case "session.tool.called":
            case "session.tool.success":
            case "session.tool.failed":
                {
                    var id = ReadStr(data["callID"]) ?? ReadStr(data["id"]) ?? Guid.NewGuid().ToString("N");
                    var status = type == "session.tool.called" ? "running" : type == "session.tool.success" ? "done" : "error";
                    if (_emitted.Add($"v2tool:{id}:{status}"))
                    {
                        var name = ReadStr(data["tool"]) ?? ReadStr(data["name"]) ?? "tool";
                        _sink?.Part(new JsonObject
                        {
                            ["kind"] = "tool",
                            ["id"] = id,
                            ["name"] = name,
                            ["title"] = ReadStr(data["title"]) ?? name,
                            ["input"] = data["input"]?.DeepClone() ?? new JsonObject(),
                            ["status"] = status,
                            ["output"] = ReadStr(data["output"]) ?? ReadStr(data["error"]) ?? string.Empty,
                        });
                    }

                    break;
                }
            case "session.step.ended":
                EmitUsage(data["tokens"] as JsonObject, data["cost"], ReadStr(data["id"]) ?? Guid.NewGuid().ToString("N"));
                break;
            case "permission.asked":
                _sink?.Asked(new JsonObject
                {
                    ["id"] = ReadStr(data["id"]) ?? string.Empty,
                    ["kind"] = "permission",
                    ["text"] = ReadStr(data["title"]) ?? ReadStr(data["permission"]) ?? "Permission required",
                    ["options"] = new JsonArray("once", "always", "reject"),
                });
                break;
            case "permission.replied":
                if (ReadStr(data["id"]) is { Length: > 0 } pid)
                {
                    _sink?.Answered(pid, ReadStr(data["decision"]) ?? "replied");
                }

                break;
            case "form.created":
                _sink?.Asked(new JsonObject
                {
                    ["id"] = ReadStr(data["id"]) ?? string.Empty,
                    ["kind"] = "question",
                    ["text"] = ReadStr(data["title"]) ?? ReadStr(data["question"]) ?? "Question",
                    ["options"] = new JsonArray(),
                });
                break;
            case "form.replied":
            case "form.cancelled":
                if (ReadStr(data["id"]) is { Length: > 0 } fid)
                {
                    _sink?.Answered(fid, type == "form.cancelled" ? "cancel" : "replied");
                }

                break;
        }
    }

    private void EmitUsage(JsonObject? tokens, JsonNode? costNode, string id)
    {
        if (tokens is null)
        {
            return;
        }

        var cache = tokens["cache"] as JsonObject;
        var cacheRead = ReadLong(cache?["read"]);
        var cacheWrite = ReadLong(cache?["write"]);
        var input = ReadLong(tokens["input"]) + cacheRead;
        var output = ReadLong(tokens["output"]);
        var reasoning = ReadLong(tokens["reasoning"]);
        var cost = ReadDouble(costNode);
        var evt = new JsonObject
        {
            ["kind"] = "usage",
            ["id"] = id,
            ["input"] = input,
            ["output"] = output,
            ["reasoning"] = reasoning,
            ["cache_read"] = cacheRead,
            ["cache_write"] = cacheWrite,
            ["cost"] = cost,
            ["context"] = input + cacheWrite,
        };
        if (_window > 0)
        {
            evt["window"] = _window;
        }

        _sink?.Part(evt);
    }

    private async Task ResyncAsync(CancellationToken ct)
    {
        if (_major >= 2)
        {
            var res = await CallJsonAsync(HttpMethod.Get, $"/api/session/{Uri.EscapeDataString(_sessionId)}/message", null, 30_000, ct).ConfigureAwait(false);
            var list = (res?["data"] as JsonArray ?? []).OfType<JsonObject>().Reverse().ToList();
            foreach (var m in list)
            {
                if (ReadStr(m["type"]) == "compaction" && ReadLong(m["time"]?["created"]) >= _compactSince - 1000)
                {
                    _compacting?.TrySetResult(true);
                }
            }

            if (list.LastOrDefault() is { } last && ReadStr(last["type"]) == "idle")
            {
                _sink?.TurnEnded("stop", at: ReadLong(last["time"]?["created"]));
            }
        }
        else
        {
            var msgs = await CallJsonAsync(HttpMethod.Get, V1Path($"/session/{Uri.EscapeDataString(_sessionId)}/message"), null, 30_000, ct).ConfigureAwait(false) as JsonArray;
            long lastDone = 0;
            if (msgs is not null)
            {
                foreach (var m in msgs.OfType<JsonObject>())
                {
                    foreach (var p in (m["parts"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        EmitV1Part(p);
                    }

                    var completed = ReadLong(m["info"]?["time"]?["completed"]);
                    if (completed > lastDone)
                    {
                        lastDone = completed;
                    }
                }
            }

            var statusMap = await CallJsonAsync(HttpMethod.Get, V1Path("/session/status"), null, 30_000, ct).ConfigureAwait(false) as JsonObject;
            var status = ReadStr(statusMap?[_sessionId]?["type"]) ?? ReadStr(statusMap?[_sessionId]) ?? string.Empty;
            if (status is "" or "idle" && lastDone > 0)
            {
                _sink?.TurnEnded("stop", at: lastDone, turnRef: _turnRef);
            }
        }
    }

    internal static JsonObject? MapV2ContextUsage(JsonObject obj)
    {
        var used = ReadInt(obj["used"]) ?? ReadInt(obj["totalTokens"]) ?? 0;
        var window = ReadInt(obj["window"]) ?? ReadInt(obj["maxTokens"]) ?? 0;
        var res = new JsonObject
        {
            ["kind"] = "context",
            ["id"] = "context",
            ["used"] = used,
            ["window"] = window,
        };
        if (obj["categories"] is JsonArray cats)
        {
            res["categories"] = cats.DeepClone();
        }

        return res;
    }

    internal static JsonObject? EstimateContext(JsonNode? raw, int window)
    {
        var arr = raw as JsonArray ?? (raw?["data"] as JsonArray);
        if (arr is null || arr.Count == 0)
        {
            return null;
        }

        long used = 0;
        long textTokens = 0;
        foreach (var item in arr.OfType<JsonObject>())
        {
            var tokens = item["info"]?["tokens"] as JsonObject ?? item["tokens"] as JsonObject;
            if (tokens is not null)
            {
                var cache = tokens["cache"] as JsonObject;
                var promptSize = ReadLong(tokens["input"]) + ReadLong(cache?["read"]) + ReadLong(cache?["write"]);
                if (promptSize > 0)
                {
                    used = promptSize;
                }
            }

            foreach (var p in (item["parts"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (ReadStr(p["text"]) is { Length: > 0 } t)
                {
                    textTokens += Math.Max(1, t.Length / 4);
                }
            }
        }

        if (used <= 0)
        {
            return null;
        }

        var baseline = Math.Max(0, used - textTokens);
        var categories = new JsonArray();
        if (baseline > 0)
        {
            categories.Add(new JsonObject { ["id"] = "opencode:baseline", ["tokens"] = baseline });
        }

        if (textTokens > 0)
        {
            categories.Add(new JsonObject { ["id"] = "messages", ["tokens"] = Math.Min(used, textTokens) });
        }

        return new JsonObject
        {
            ["kind"] = "context",
            ["id"] = "context",
            ["used"] = used,
            ["window"] = window,
            ["estimated"] = true,
            ["categories"] = categories,
        };
    }

    private string V1Path(string path) =>
        $"{path}{(path.Contains('?') ? '&' : '?')}directory={Uri.EscapeDataString(_cwd)}";

    private async Task<JsonNode?> CallJsonAsync(HttpMethod method, string path, JsonObject? body, int timeoutMs, CancellationToken ct)
    {
        var (status, node, raw) = await CallRawAsync(method, path, body, timeoutMs, ct).ConfigureAwait(false);
        if ((int)status < 200 || (int)status >= 300)
        {
            throw new InvalidOperationException($"{method.Method} {path}: HTTP {(int)status} {raw[..Math.Min(raw.Length, 300)]}");
        }

        return node;
    }

    private async Task<(HttpStatusCode Status, JsonNode? Node, string Raw)> CallRawAsync(
        HttpMethod method, string path, JsonObject? body, int timeoutMs, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        using var req = new HttpRequestMessage(method, _baseUrl + path);
        if (body is not null)
        {
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var res = await _http!.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        var raw = await res.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        JsonNode? parsed = null;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                parsed = JsonNode.Parse(raw);
            }
            catch (JsonException)
            {
            }
        }

        return (res.StatusCode, parsed, raw);
    }

    private static async Task<(Process Proc, string Url, string Password)> StartServeAsync(
        IReadOnlyList<string> argv, string cwd, IReadOnlyDictionary<string, string>? env, bool printsPassword, CancellationToken ct)
    {
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

        var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = argv[0],
            WorkingDirectory = Directory.Exists(cwd) ? cwd : Environment.CurrentDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        for (var i = 1; i < argv.Count; i++)
        {
            proc.StartInfo.ArgumentList.Add(argv[i]);
        }

        if (env is not null)
        {
            foreach (var (k, v) in env)
            {
                proc.StartInfo.Environment[k] = v;
            }
        }

        proc.StartInfo.Environment["OPENCODE_SERVER_PASSWORD"] = password;
        if (!proc.Start())
        {
            throw new InvalidOperationException($"failed to start {argv[0]}");
        }

        var urlTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pwdTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnLine(string? line)
        {
            if (string.IsNullOrEmpty(line))
            {
                return;
            }

            var lm = ListeningRegex().Match(line);
            if (lm.Success)
            {
                urlTcs.TrySetResult(lm.Groups[1].Value.TrimEnd('/'));
            }

            var pm = PasswordRegex().Match(line);
            if (pm.Success)
            {
                pwdTcs.TrySetResult(pm.Groups[1].Value);
            }
        }

        proc.OutputDataReceived += (_, e) => OnLine(e.Data);
        proc.ErrorDataReceived += (_, e) => OnLine(e.Data);
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ServerStartTimeoutMs);
        var url = await urlTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        if (printsPassword)
        {
            var finished = await Task.WhenAny(pwdTcs.Task, Task.Delay(PasswordGraceMs, timeoutCts.Token)).ConfigureAwait(false);
            if (finished == pwdTcs.Task)
            {
                password = await pwdTcs.Task.ConfigureAwait(false);
            }
        }

        return (proc, url, password);
    }

    private static (string Provider, string Model)? ParseModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        var slash = model.IndexOf('/');
        return slash > 0 && slash < model.Length - 1
            ? (model[..slash], model[(slash + 1)..])
            : null;
    }

    private static string? ReadStr(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static int? ReadInt(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out int n) ? n : null;

    private static long ReadLong(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out long n) ? n : 0;

    private static double ReadDouble(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out double d) && double.IsFinite(d) ? d : 0;

    [GeneratedRegex(@"listening on (https?://\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex ListeningRegex();

    [GeneratedRegex(@"^server password (\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordRegex();
}
