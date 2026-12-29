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
    private string? _stepModel;
    private string? _agent;
    private string? _variant;
    private string? _waitMcp;
    private string _sessionId = string.Empty;
    private IAdapterSink? _sink;
    private CancellationTokenSource? _streamCts;
    private Task? _streamTask;
    private readonly Dictionary<string, int> _limits = new(StringComparer.Ordinal);
    private bool _tellsContext = true;
    private long _sentAt;
    private string? _turnRef;
    private readonly HashSet<string> _copies = new(StringComparer.Ordinal);
    private readonly HashSet<string> _emitted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _roles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _summaries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sentTexts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _toolNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonNode?> _toolInputs = new(StringComparer.Ordinal);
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
        _stepModel = _model;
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

        await LoadLimitsAsync(cancellationToken).ConfigureAwait(false);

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
        if (!request.Busy)
        {
            _sentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _turnRef = null;
        }

        if (!string.IsNullOrEmpty(request.Text))
        {
            _sentTexts.Add(request.Text);
        }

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
                var raw = ReadStr(request.Reply);
                var decision = raw is "once" or "always" or "reject" ? raw : "reject";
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
            else if ((ReadStr(request.Reply) == "reject" && string.IsNullOrEmpty(request.Text)) || request.Text == Withdrawn)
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
                var questions = (request.Ask?["questions"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                var per = PerQuestion(questions, request.Reply, request.Text);
                var answer = new JsonObject();
                for (var i = 0; i < questions.Count; i++)
                {
                    var key = ReadStr(questions[i]["key"]);
                    var values = i < per.Count ? per[i] : [];
                    if (key is { Length: > 0 } && values.Count > 0)
                    {
                        var multiple = questions[i]["multiple"]?.GetValueKind() == JsonValueKind.True;
                        answer[key] = multiple
                            ? new JsonArray([.. values.Select(v => (JsonNode?)v)])
                            : JsonValue.Create(values[0]);
                    }
                }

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
                var questions = (request.Ask?["questions"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                var per = PerQuestion(questions, request.Reply, request.Text);
                var answers = new JsonArray();
                foreach (var values in per)
                {
                    answers.Add(new JsonArray([.. values.Select(v => (JsonNode?)v)]));
                }

                while (answers.Count < questions.Count)
                {
                    answers.Add(new JsonArray());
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
        var window = CurrentWindow();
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
                    var mapped = MapV2ContextUsage(obj["data"] as JsonObject ?? obj);
                    if (mapped is not null)
                    {
                        return mapped;
                    }
                }
            }

            var ctxNode = await CallJsonAsync(HttpMethod.Get, $"/api/session/{Uri.EscapeDataString(_sessionId)}/context", null, 30_000, cancellationToken).ConfigureAwait(false);
            return EstimateContext(ctxNode, window);
        }
        else
        {
            var msgs = await CallJsonAsync(HttpMethod.Get, V1Path($"/session/{Uri.EscapeDataString(_sessionId)}/message"), null, 30_000, cancellationToken).ConfigureAwait(false);
            return EstimateContext(msgs, window);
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
            var path = $"/api/session/{Uri.EscapeDataString(threadId)}";
            var res = await CallJsonAsync(HttpMethod.Get, path, null, 60_000, ct).ConfigureAwait(false) as JsonObject;
            var info = res?["data"] as JsonObject ?? [];
            if (!string.IsNullOrEmpty(_agent) && _agent != ReadStr(info["agent"]))
            {
                await CallJsonAsync(HttpMethod.Post, $"{path}/agent", new JsonObject { ["agent"] = _agent }, 60_000, ct).ConfigureAwait(false);
            }

            if (V2ModelObject() is { } modelObj)
            {
                var now = info["model"] as JsonObject;
                if (ReadStr(modelObj["id"]) != ReadStr(now?["id"])
                    || ReadStr(modelObj["providerID"]) != ReadStr(now?["providerID"])
                    || (ReadStr(modelObj["variant"]) ?? string.Empty) != (ReadStr(now?["variant"]) ?? string.Empty))
                {
                    await CallJsonAsync(HttpMethod.Post, $"{path}/model", new JsonObject { ["model"] = modelObj }, 60_000, ct).ConfigureAwait(false);
                }
            }

            return threadId;
        }

        var body = new JsonObject
        {
            ["location"] = new JsonObject { ["directory"] = _cwd },
        };
        if (V2ModelObject() is { } m)
        {
            body["model"] = m;
        }

        if (!string.IsNullOrEmpty(_agent))
        {
            body["agent"] = _agent;
        }

        var created = await CallJsonAsync(HttpMethod.Post, "/api/session", body, 60_000, ct).ConfigureAwait(false) as JsonObject;
        var data = created?["data"] as JsonObject;
        return ReadStr(data?["id"]) ?? throw new InvalidOperationException("opencode v2 POST /api/session returned no data.id");
    }

    private JsonObject? V2ModelObject()
    {
        if (ParseModel(_model) is not { } parsed)
        {
            return null;
        }

        var obj = new JsonObject
        {
            ["id"] = parsed.Model,
            ["providerID"] = parsed.Provider,
        };
        if (!string.IsNullOrEmpty(_variant))
        {
            obj["variant"] = _variant;
        }

        return obj;
    }

    private async Task WaitForMcpAsync(string serverName, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(WaitMcpTimeoutMs);
        var path = $"/api/mcp?location[directory]={Uri.EscapeDataString(_cwd)}";
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            string? status = null;
            try
            {
                var res = await CallJsonAsync(HttpMethod.Get, path, null, 10_000, ct).ConfigureAwait(false) as JsonObject;
                var list = res?["data"] as JsonArray ?? [];
                var found = list.OfType<JsonObject>().FirstOrDefault(s => ReadStr(s["name"]) == serverName);
                status = ReadStr(found?["status"]?["status"]);
            }
            catch (Exception)
            {
                return;
            }

            if (status == "connected")
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
                return;
            }

            if (status is { Length: > 0 } && status != "pending")
            {
                return;
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    private async Task LoadLimitsAsync(CancellationToken ct)
    {
        try
        {
            if (_major >= 2)
            {
                var res = await CallJsonAsync(HttpMethod.Get, $"/api/model?location[directory]={Uri.EscapeDataString(_cwd)}", null, 15_000, ct).ConfigureAwait(false) as JsonObject;
                var list = res?["data"] as JsonArray ?? [];
                foreach (var m in list.OfType<JsonObject>())
                {
                    var pid = ReadStr(m["providerID"]);
                    var mid = ReadStr(m["id"]);
                    var ctx = ReadInt(m["limit"]?["context"]);
                    if (pid is { Length: > 0 } && mid is { Length: > 0 } && ctx is > 0)
                    {
                        _limits[$"{pid}/{mid}"] = ctx.Value;
                    }
                }
            }
            else
            {
                var res = await CallJsonAsync(HttpMethod.Get, V1Path("/config/providers"), null, 15_000, ct).ConfigureAwait(false) as JsonObject;
                foreach (var p in (res?["providers"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var pid = ReadStr(p["id"]);
                    if (pid is not { Length: > 0 } || p["models"] is not JsonObject models)
                    {
                        continue;
                    }

                    foreach (var (mid, mNode) in models)
                    {
                        var ctx = ReadInt(mNode?["limit"]?["context"]);
                        if (ctx is > 0)
                        {
                            _limits[$"{pid}/{mid}"] = ctx.Value;
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
        }
    }

    private int CurrentWindow()
    {
        var key = _stepModel ?? _model ?? string.Empty;
        return _limits.TryGetValue(key, out var w) ? w : 0;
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
                if (props["info"] is JsonObject info)
                {
                    TrackV1Message(info);
                }

                break;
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
                _sink?.Asked(BuildV1QuestionAsk(props));
                break;
            case "question.replied":
            case "question.rejected":
                if (ReadStr(props["requestID"]) is { Length: > 0 } qid)
                {
                    _sink?.Answered(qid, type == "question.rejected" ? "cancel" : "replied");
                }

                break;
        }
    }

    private void TrackV1Message(JsonObject info)
    {
        var id = ReadStr(info["id"]);
        if (string.IsNullOrEmpty(id))
        {
            return;
        }

        var role = ReadStr(info["role"]) ?? string.Empty;
        _roles[id] = role;
        if (role == "user" && _turnRef is null && _sentAt > 0 && ReadLong(info["time"]?["created"]) >= _sentAt)
        {
            _turnRef = id;
        }

        if (info["summary"]?.GetValueKind() == JsonValueKind.True)
        {
            _summaries.Add(id);
        }
        else if (role == "assistant"
            && ReadStr(info["providerID"]) is { Length: > 0 } pid
            && ReadStr(info["modelID"]) is { Length: > 0 } mid)
        {
            _model = $"{pid}/{mid}";
            _stepModel = _model;
        }
    }

    private void EmitV1Part(JsonObject part)
    {
        if (part["synthetic"]?.GetValueKind() == JsonValueKind.True)
        {
            return;
        }

        var msgId = ReadStr(part["messageID"]) ?? string.Empty;
        if (msgId.Length > 0 && (_copies.Contains(msgId) || _summaries.Contains(msgId)))
        {
            return;
        }

        _roles.TryGetValue(msgId, out var role);
        if (role == "user")
        {
            return;
        }

        var partId = ReadStr(part["id"]) ?? Guid.NewGuid().ToString("N");
        var pType = ReadStr(part["type"]);
        switch (pType)
        {
            case "text":
                if (part["time"]?["end"] is not null && ReadStr(part["text"]) is { Length: > 0 } txt)
                {
                    if (role is null && _sentTexts.Contains(txt))
                    {
                        return;
                    }

                    if (_emitted.Add($"text:{partId}"))
                    {
                        _sink?.Part(new JsonObject { ["kind"] = "text", ["id"] = partId, ["text"] = txt });
                    }
                }

                break;
            case "reasoning":
                if (part["time"]?["end"] is not null && ReadStr(part["text"])?.Trim() is { Length: > 0 } && _emitted.Add($"reasoning:{partId}"))
                {
                    _sink?.Part(new JsonObject { ["kind"] = "reasoning", ["id"] = partId, ["text"] = ReadStr(part["text"])! });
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
                            var input = state?["input"]?.DeepClone() ?? new JsonObject();
                            var tool = new JsonObject
                            {
                                ["kind"] = "tool",
                                ["id"] = partId,
                                ["name"] = name,
                                ["title"] = ReadStr(state?["title"]) ?? ToolTitle(name, input),
                                ["input"] = input,
                                ["status"] = mapped,
                                ["output"] = st == "completed" ? (ReadStr(state?["output"]) ?? string.Empty) : st == "error" ? (ReadStr(state?["error"]) ?? string.Empty) : string.Empty,
                            };
                            if (st is "completed" or "error" && DiffOf(state?["metadata"]) is { } diff)
                            {
                                tool["diff"] = diff;
                            }

                            _sink?.Part(tool);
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
        var data = evt["data"] as JsonObject ?? new JsonObject();
        var sid = ReadStr(data["sessionID"]) ?? ReadStr(data["sessionId"]) ?? ReadStr(data["form"]?["sessionID"]);
        if (sid is { Length: > 0 } && sid != _sessionId)
        {
            return;
        }

        if (_compacting is not null)
        {
            if (type is "session.compaction.ended" or "session.execution.succeeded")
            {
                _compacting.TrySetResult(true);
            }
            else if (type is "session.compaction.failed" or "session.execution.failed")
            {
                _compacting.TrySetException(new InvalidOperationException(ErrorText(data["error"]) ?? "compaction failed"));
            }
            else if (type == "session.execution.interrupted")
            {
                _compacting.TrySetException(new InvalidOperationException("сжатие прервано"));
            }

            return;
        }

        var msg = ReadStr(data["assistantMessageID"]) ?? string.Empty;
        switch (type)
        {
            case "session.execution.started":
                _sink?.TurnStarted();
                break;
            case "session.execution.succeeded":
                _sink?.TurnEnded("stop");
                break;
            case "session.execution.interrupted":
                _sink?.TurnEnded("interrupted");
                break;
            case "session.execution.failed":
                _sink?.TurnEnded("error", ErrorText(data["error"]) ?? "opencode reported a failed turn");
                break;
            case "session.text.ended":
                if (ReadStr(data["text"]) is { Length: > 0 } txt)
                {
                    var id = $"{msg}:t{ReadLong(data["ordinal"])}";
                    if (_emitted.Add($"v2text:{id}"))
                    {
                        _sink?.Part(new JsonObject { ["kind"] = "text", ["id"] = id, ["text"] = txt });
                    }
                }

                break;
            case "session.reasoning.ended":
                if (ReadStr(data["text"])?.Trim() is { Length: > 0 })
                {
                    var id = $"{msg}:r{ReadLong(data["ordinal"])}";
                    if (_emitted.Add($"v2reason:{id}"))
                    {
                        _sink?.Part(new JsonObject { ["kind"] = "reasoning", ["id"] = id, ["text"] = ReadStr(data["text"])! });
                    }
                }

                break;
            case "session.tool.input.started":
                if (ReadStr(data["id"]) is { Length: > 0 } startId)
                {
                    _toolNames[startId] = ReadStr(data["name"]) ?? "tool";
                }

                break;
            case "session.tool.called":
                {
                    var id = ReadStr(data["id"]) ?? Guid.NewGuid().ToString("N");
                    _toolInputs[id] = data["input"]?.DeepClone();
                    EmitV2Tool(id, "running", data["input"], string.Empty, null);
                    break;
                }
            case "session.tool.success":
                {
                    var id = ReadStr(data["id"]) ?? Guid.NewGuid().ToString("N");
                    _toolInputs.TryGetValue(id, out var input);
                    EmitV2Tool(id, "done", input, ContentText(data["content"]), data["metadata"]);
                    _toolInputs.Remove(id);
                    break;
                }
            case "session.tool.failed":
                {
                    var id = ReadStr(data["id"]) ?? Guid.NewGuid().ToString("N");
                    _toolInputs.TryGetValue(id, out var input);
                    EmitV2Tool(id, "error", input, ErrorText(data["error"]) ?? string.Empty, null);
                    _toolInputs.Remove(id);
                    break;
                }
            case "session.step.started":
                {
                    var m = data["model"] as JsonObject;
                    if (ReadStr(m?["providerID"]) is { Length: > 0 } pid && ReadStr(m?["id"]) is { Length: > 0 } mid)
                    {
                        _stepModel = $"{pid}/{mid}";
                    }

                    break;
                }
            case "session.step.ended":
                EmitUsage(data["tokens"] as JsonObject, data["cost"], $"{msg}:usage");
                break;
            case "session.compaction.ended":
                _sink?.Part(new JsonObject { ["kind"] = "system", ["code"] = "compacted", ["text"] = "Контекст сжат" });
                break;
            case "permission.asked":
                _sink?.Asked(BuildV2PermissionAsk(data));
                break;
            case "permission.replied":
                if (ReadStr(data["requestID"]) is { Length: > 0 } permId)
                {
                    _sink?.Answered(permId, ReadStr(data["reply"]) ?? "replied");
                }

                break;
            case "form.created":
                if (data["form"] is JsonObject form)
                {
                    _sink?.Asked(BuildV2FormAsk(form));
                }

                break;
            case "form.replied":
                if (ReadStr(data["id"]) is { Length: > 0 } frId)
                {
                    _sink?.Answered(frId, "answer");
                }

                break;
            case "form.cancelled":
                if (ReadStr(data["id"]) is { Length: > 0 } fcId)
                {
                    _sink?.Answered(fcId, "reject");
                }

                break;
        }
    }

    private void EmitV2Tool(string id, string status, JsonNode? input, string output, JsonNode? metadata)
    {
        if (!_emitted.Add($"v2tool:{id}:{status}"))
        {
            return;
        }

        var name = _toolNames.GetValueOrDefault(id, "tool");
        var tool = new JsonObject
        {
            ["kind"] = "tool",
            ["id"] = id,
            ["name"] = name,
            ["title"] = ToolTitle(name, input),
            ["input"] = input?.DeepClone() ?? new JsonObject(),
            ["status"] = status,
            ["output"] = output,
        };
        if (DiffOf(metadata) is { } diff)
        {
            tool["diff"] = diff;
        }

        _sink?.Part(tool);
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
        var window = CurrentWindow();
        if (window > 0)
        {
            evt["window"] = window;
        }

        _sink?.Part(evt);
    }

    internal async Task ResyncAsync(CancellationToken ct)
    {
        if (_major >= 2)
        {
            var res = await CallJsonAsync(HttpMethod.Get, $"/api/session/{Uri.EscapeDataString(_sessionId)}/message", null, 30_000, ct).ConfigureAwait(false);
            var list = (res?["data"] as JsonArray ?? []).OfType<JsonObject>().Reverse().ToList();
            foreach (var m in list)
            {
                var made = ReadLong(m["time"]?["created"]);
                var mType = ReadStr(m["type"]);
                if (mType == "compaction" && _compacting is not null && made >= _compactSince - 1000)
                {
                    var st = ReadStr(m["status"]);
                    if (st == "completed")
                    {
                        _compacting.TrySetResult(true);
                    }
                    else if (st == "failed")
                    {
                        _compacting.TrySetException(new InvalidOperationException(ErrorText(m["error"]) ?? "compaction failed"));
                    }
                }

                if (mType != "assistant")
                {
                    continue;
                }

                var id = ReadStr(m["id"]) ?? string.Empty;
                var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var p in (m["content"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var pType = ReadStr(p["type"]) ?? string.Empty;
                    var n = ordinals.GetValueOrDefault(pType, 0);
                    ordinals[pType] = n + 1;
                    if (pType == "text" && ReadStr(p["text"]) is { Length: > 0 } txt)
                    {
                        var partId = $"{id}:t{n}";
                        if (_emitted.Add($"v2text:{partId}"))
                        {
                            _sink?.Part(new JsonObject { ["kind"] = "text", ["id"] = partId, ["text"] = txt });
                        }
                    }
                    else if (pType == "reasoning" && ReadStr(p["text"])?.Trim() is { Length: > 0 })
                    {
                        var partId = $"{id}:r{n}";
                        if (_emitted.Add($"v2reason:{partId}"))
                        {
                            _sink?.Part(new JsonObject { ["kind"] = "reasoning", ["id"] = partId, ["text"] = ReadStr(p["text"])! });
                        }
                    }
                    else if (pType == "tool")
                    {
                        var state = p["state"] as JsonObject;
                        var st = ReadStr(state?["status"]);
                        var toolId = ReadStr(p["id"]) ?? Guid.NewGuid().ToString("N");
                        _toolNames[toolId] = ReadStr(p["name"]) ?? "tool";
                        if (st == "completed")
                        {
                            EmitV2Tool(toolId, "done", state?["input"], ContentText(state?["content"]), state?["metadata"]);
                        }
                        else if (st == "error")
                        {
                            EmitV2Tool(toolId, "error", state?["input"], ErrorText(state?["error"]) ?? string.Empty, null);
                        }
                        else if (st == "running")
                        {
                            EmitV2Tool(toolId, "running", state?["input"], string.Empty, null);
                        }
                    }
                }

                if (m["tokens"] is JsonObject tokens && m["time"]?["completed"] is not null)
                {
                    var usageId = $"{id}:usage";
                    if (_emitted.Add($"v2usage:{usageId}"))
                    {
                        EmitUsage(tokens, m["cost"], usageId);
                    }
                }
            }

            if (list.LastOrDefault() is { } last && ReadStr(last["type"]) == "idle")
            {
                var outcome = ReadStr(last["outcome"]);
                var reason = outcome == "interrupted" ? "interrupted" : outcome == "failed" ? "error" : "stop";
                _sink?.TurnEnded(reason, at: ReadLong(last["time"]?["created"]));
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
                    if (m["info"] is JsonObject info)
                    {
                        TrackV1Message(info);
                    }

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

    internal static JsonObject? MapV2ContextUsage(JsonObject data)
    {
        var windowObj = data["window"] as JsonObject;
        var used = ReadInt(data["estimatedTotal"]) ?? 0;
        var limit = ReadInt(windowObj?["limit"]) ?? 0;
        if (used <= 0 || limit <= 0 || data["buckets"] is not JsonArray rawBuckets)
        {
            return null;
        }

        var buckets = rawBuckets.OfType<JsonObject>()
            .Where(b => ReadStr(b["id"]) is { Length: > 0 } && ReadInt(b["tokens"]) is > 0)
            .ToList();

        var categories = new JsonArray();
        foreach (var b in buckets)
        {
            categories.Add(new JsonObject
            {
                ["key"] = $"opencode:{ReadStr(b["id"])}",
                ["tokens"] = ReadInt(b["tokens"])!.Value,
            });
        }

        var reserve = ReadInt(windowObj?["reserve"]) ?? 0;
        if (reserve > 0)
        {
            categories.Add(new JsonObject
            {
                ["key"] = "autocompact_buffer",
                ["tokens"] = reserve,
            });
        }

        var files = new JsonArray();
        var skills = new JsonArray();
        foreach (var b in buckets)
        {
            var bid = ReadStr(b["id"]);
            if (bid is not ("agents_global" or "agents_local" or "skills"))
            {
                continue;
            }

            foreach (var item in (b["items"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var label = ReadStr(item["label"]);
                if (string.IsNullOrEmpty(label))
                {
                    continue;
                }

                var tokens = ReadInt(item["tokens"]) ?? 0;
                if (bid == "skills")
                {
                    skills.Add(new JsonObject { ["name"] = label, ["tokens"] = tokens });
                }
                else
                {
                    files.Add(new JsonObject { ["path"] = label, ["tokens"] = tokens });
                }
            }
        }

        var evt = new JsonObject
        {
            ["kind"] = "context",
            ["id"] = "context",
            ["used"] = used,
            ["window"] = limit,
            ["categories"] = categories,
        };
        var threshold = ReadInt(windowObj?["compactionTrigger"]) ?? 0;
        if (threshold > 0)
        {
            evt["threshold"] = threshold;
        }

        if (files.Count > 0 || skills.Count > 0)
        {
            var groups = new JsonObject();
            if (files.Count > 0)
            {
                groups["memory_files"] = files;
            }

            if (skills.Count > 0)
            {
                groups["skills"] = skills;
            }

            evt["groups"] = groups;
        }

        return evt;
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

            foreach (var p in (item["parts"] as JsonArray ?? item["content"] as JsonArray ?? []).OfType<JsonObject>())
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
            categories.Add(new JsonObject { ["key"] = "opencode:baseline", ["tokens"] = baseline });
        }

        if (textTokens > 0)
        {
            categories.Add(new JsonObject { ["key"] = "opencode:chat", ["tokens"] = Math.Min(used, textTokens) });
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

    internal static JsonObject BuildV1QuestionAsk(JsonObject p)
    {
        var questions = new JsonArray();
        var rawQs = p["questions"] as JsonArray ?? [];
        var idx = 0;
        foreach (var q in rawQs.OfType<JsonObject>())
        {
            var rawOpts = (q["options"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var opts = new JsonArray([.. rawOpts.Select(o => (JsonNode?)(ReadStr(o["label"]) ?? string.Empty))]);
            var explained = BuildExplained(rawOpts);
            var qObj = new JsonObject
            {
                ["key"] = $"q{idx++}",
                ["header"] = ReadStr(q["header"]) ?? string.Empty,
                ["text"] = ReadStr(q["question"]) ?? string.Empty,
                ["options"] = opts,
                ["multiple"] = q["multiple"]?.GetValueKind() == JsonValueKind.True,
                ["custom"] = q["custom"]?.GetValueKind() != JsonValueKind.False,
            };
            if (explained.Count > 0)
            {
                qObj["explained"] = explained;
            }

            questions.Add(qObj);
        }

        return new JsonObject
        {
            ["id"] = ReadStr(p["id"]) ?? string.Empty,
            ["kind"] = "question",
            ["text"] = string.Join("\n", questions.OfType<JsonObject>().Select(q => ReadStr(q["text"]) ?? ReadStr(q["header"]) ?? string.Empty).Where(s => s.Length > 0)),
            ["options"] = questions.Count > 0 ? questions[0]!["options"]!.DeepClone() : new JsonArray(),
            ["questions"] = questions,
        };
    }

    internal static JsonObject BuildV2PermissionAsk(JsonObject data)
    {
        var resources = (data["resources"] as JsonArray ?? []).Select(ReadStr).Where(s => s is { Length: > 0 }).OfType<string>().ToList();
        var action = ReadStr(data["action"]) ?? "Permission required";
        return new JsonObject
        {
            ["id"] = ReadStr(data["id"]) ?? string.Empty,
            ["kind"] = "permission",
            ["text"] = resources.Count > 0 ? $"{action}: {string.Join(", ", resources)}" : action,
            ["options"] = new JsonArray("once", "always", "reject"),
        };
    }

    internal static JsonObject BuildV2FormAsk(JsonObject form)
    {
        var questions = new JsonArray();
        foreach (var f in (form["fields"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var rawOpts = (f["options"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var opts = new JsonArray([.. rawOpts.Select(o => (JsonNode?)(ReadStr(o["label"]) ?? ReadStr(o["value"]) ?? string.Empty))]);
            var explained = BuildExplained(rawOpts);
            var qObj = new JsonObject
            {
                ["key"] = ReadStr(f["key"]) ?? string.Empty,
                ["header"] = ReadStr(f["title"]) ?? string.Empty,
                ["text"] = ReadStr(f["description"]) ?? ReadStr(f["title"]) ?? string.Empty,
                ["options"] = opts,
                ["multiple"] = ReadStr(f["type"]) == "multiselect",
                ["custom"] = f["custom"]?.GetValueKind() != JsonValueKind.False,
            };
            if (explained.Count > 0)
            {
                qObj["explained"] = explained;
            }

            questions.Add(qObj);
        }

        var text = string.Join("\n", questions.OfType<JsonObject>().Select(q => ReadStr(q["text"]) ?? ReadStr(q["header"]) ?? string.Empty).Where(s => s.Length > 0));
        if (text.Length == 0)
        {
            text = ReadStr(form["title"]) ?? string.Empty;
        }

        return new JsonObject
        {
            ["id"] = ReadStr(form["id"]) ?? string.Empty,
            ["kind"] = "question",
            ["text"] = text,
            ["options"] = questions.Count > 0 ? questions[0]!["options"]!.DeepClone() : new JsonArray(),
            ["questions"] = questions,
        };
    }

    private static JsonArray BuildExplained(List<JsonObject> rawOpts)
    {
        var arr = new JsonArray();
        foreach (var o in rawOpts)
        {
            var label = ReadStr(o["label"]) ?? ReadStr(o["value"]);
            var desc = ReadStr(o["description"]);
            if (label is { Length: > 0 } && desc is { Length: > 0 })
            {
                arr.Add(new JsonObject { ["label"] = label, ["description"] = desc });
            }
        }

        return arr;
    }

    private static List<List<string>> PerQuestion(List<JsonObject> questions, JsonNode? reply, string? text)
    {
        var labels = new List<string>();
        if (reply is JsonArray arr)
        {
            foreach (var item in arr)
            {
                labels.Add(ReadStr(item) ?? string.Empty);
            }
        }
        else if (ReadStr(reply) is { Length: > 0 } single && single != "answer")
        {
            labels.Add(single);
        }

        if (questions.Count > 1 && labels.Count == questions.Count)
        {
            return labels.Select((l, i) =>
            {
                if (string.IsNullOrEmpty(l))
                {
                    return new List<string>();
                }

                return questions[i]["multiple"]?.GetValueKind() == JsonValueKind.True
                    ? ChoicesOf(questions[i], l)
                    : [l];
            }).ToList();
        }

        var first = !string.IsNullOrEmpty(text) ? new List<string> { text } : labels;
        return [first];
    }

    private static List<string> ChoicesOf(JsonObject question, string value)
    {
        var known = (question["options"] as JsonArray ?? [])
            .Select(ReadStr)
            .Where(s => s is { Length: > 0 })
            .OfType<string>()
            .OrderByDescending(s => s.Length)
            .ToList();
        var picked = new List<string>();
        var rest = value;
        foreach (var opt in known)
        {
            if (rest.Contains(opt, StringComparison.Ordinal))
            {
                picked.Add(opt);
                rest = rest.Replace(opt, string.Empty, StringComparison.Ordinal);
            }
        }

        foreach (var part in rest.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length > 0 && !picked.Contains(part, StringComparer.Ordinal))
            {
                picked.Add(part);
            }
        }

        return picked.Count > 0 ? picked : [value];
    }

    private static JsonArray? DiffOf(JsonNode? metadata)
    {
        if (metadata is not JsonObject m)
        {
            return null;
        }

        if (m["filediff"] is JsonObject fd && ReadStr(fd["file"]) is { Length: > 0 } fpath)
        {
            var entry = new JsonObject
            {
                ["path"] = fpath,
                ["added"] = ReadLong(fd["additions"]),
                ["removed"] = ReadLong(fd["deletions"]),
            };
            if (ReadStr(m["diff"]) is { Length: > 0 } patch)
            {
                entry["patch"] = patch;
            }

            return new JsonArray(entry);
        }

        if (m["files"] is JsonArray filesArr)
        {
            var diffs = new JsonArray();
            foreach (var f in filesArr.OfType<JsonObject>())
            {
                var p = ReadStr(f["file"]) ?? ReadStr(f["path"]);
                if (string.IsNullOrEmpty(p))
                {
                    continue;
                }

                var entry = new JsonObject
                {
                    ["path"] = p,
                    ["added"] = ReadLong(f["additions"]),
                    ["removed"] = ReadLong(f["deletions"]),
                };
                if ((ReadStr(f["patch"]) ?? ReadStr(f["diff"])) is { Length: > 0 } patch)
                {
                    entry["patch"] = patch;
                }

                diffs.Add(entry);
            }

            if (diffs.Count > 0)
            {
                return diffs;
            }
        }

        return null;
    }

    private static string ContentText(JsonNode? content)
    {
        if (ReadStr(content) is { } s)
        {
            return s;
        }

        if (content is JsonArray arr)
        {
            return string.Join("\n", arr.OfType<JsonObject>().Select(c => ReadStr(c["text"]) ?? string.Empty).Where(x => x.Length > 0));
        }

        return string.Empty;
    }

    private static string? ErrorText(JsonNode? err) =>
        ReadStr(err) ?? ReadStr(err?["message"]) ?? ReadStr(err?["data"]?["message"]) ?? ReadStr(err?["name"]);

    private static string ToolTitle(string name, JsonNode? input)
    {
        if (input is JsonObject obj)
        {
            foreach (var key in new[] { "description", "command", "filePath", "file_path", "path", "pattern", "url", "query" })
            {
                if (ReadStr(obj[key])?.Trim() is { Length: > 0 } v)
                {
                    var line = v.Split('\n')[0];
                    return line.Length > 120 ? line[..117] + "..." : line;
                }
            }
        }

        return name;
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
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number
            ? (v.TryGetValue(out long n) ? n : v.TryGetValue(out int i) ? i : 0)
            : 0;

    private static double ReadDouble(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out double d) && double.IsFinite(d) ? d : 0;

    [GeneratedRegex(@"listening on (https?://\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex ListeningRegex();

    [GeneratedRegex(@"^server password (\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordRegex();
}
