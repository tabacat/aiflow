using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;

namespace CliCodex;

/// <summary>
/// Pure-C# <see cref="ISessionAdapter"/> speaking JSON-RPC 2.0 to <c>codex app-server</c>.
/// </summary>
public sealed class CodexSessionAdapter : ISessionAdapter
{
    private static readonly string[] QuietNotifications =
    [
        "item/agentMessage/delta",
        "item/reasoning/summaryTextDelta",
        "item/reasoning/summaryPartAdded",
        "item/reasoning/textDelta",
        "item/commandExecution/outputDelta",
        "item/fileChange/outputDelta",
        "item/plan/delta",
    ];

    private readonly Stream? _injectedOut;
    private readonly Stream? _injectedIn;
    private Process? _proc;
    private StreamWriter? _writer;
    private readonly Lock _writeGate = new();
    private CancellationTokenSource? _readCts;
    private Task? _readTask;

    private long _nextId;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingAsk> _asks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _reqToAsk = new(StringComparer.Ordinal);

    private IAdapterSink? _sink;
    private JsonObject _threadParams = [];
    private JsonObject _turnParams = [];
    private string _threadId = string.Empty;
    private string? _turnId;
    private string? _turnRef;
    private int _turnNum;
    private int _askCount;
    private TokenCounts? _lastTotal;
    private TokenCounts? _turnBaseline;
    private string? _baselineTurnId;
    private JsonObject _limits = [];
    private CompactState? _compacting;
    private bool _closed;

    private sealed record TokenCounts(long Input, long Output, long Reasoning, long Cached, long CacheWrite, long Total);

    private sealed record PendingAsk(string AskId, string RequestId, string Method, JsonObject Params, List<string> QuestionKeys);

    private sealed class CompactState
    {
        public TaskCompletionSource<int?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? TurnId { get; set; }
        public int? After { get; set; }
    }

    public CodexSessionAdapter()
    {
    }

    internal CodexSessionAdapter(Stream serverStdin, Stream serverStdout)
    {
        _injectedOut = serverStdin;
        _injectedIn = serverStdout;
    }

    public async Task<AdapterOpened> OpenAsync(AdapterOpenRequest request, IAdapterSink sink, CancellationToken cancellationToken)
    {
        _sink = sink;
        _turnNum = request.Turn ?? 0;
        var codexCfg = request.Config?["codex"] as JsonObject ?? [];
        _threadParams = codexCfg["thread"]?.DeepClone() as JsonObject ?? [];
        _turnParams = codexCfg["turn"]?.DeepClone() as JsonObject ?? [];
        if (request.AdapterState?["rate_limits"] is JsonObject savedLimits)
        {
            _limits = savedLimits.DeepClone().AsObject();
        }

        Stream stdout;
        if (_injectedOut is not null && _injectedIn is not null)
        {
            _writer = new StreamWriter(_injectedOut, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            stdout = _injectedIn;
        }
        else
        {
            var serveArgv = (request.Config?["serve_argv"] as JsonArray ?? [])
                .Select(ReadStr)
                .Where(s => s is { Length: > 0 })
                .OfType<string>()
                .ToList();
            if (serveArgv.Count == 0)
            {
                throw new InvalidOperationException("codex adapter requires serve_argv in adapter_config");
            }

            _proc = StartProcess(serveArgv, request.Cwd, request.Env);
            _writer = new StreamWriter(_proc.StandardInput.BaseStream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            stdout = _proc.StandardOutput.BaseStream;
        }

        _readCts = new CancellationTokenSource();
        _readTask = Task.Run(() => ReadLoopAsync(stdout, _readCts.Token), CancellationToken.None);

        await HandshakeAsync(cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(request.ThreadId))
        {
            var resumeParams = _threadParams.DeepClone().AsObject();
            resumeParams["threadId"] = request.ThreadId;
            resumeParams["excludeTurns"] = true;
            var res = await CallRpcAsync("thread/resume", resumeParams, 180_000, cancellationToken).ConfigureAwait(false);
            _threadId = ReadStr(res["thread"]?["id"]) ?? request.ThreadId;
        }
        else
        {
            var res = await CallRpcAsync("thread/start", _threadParams.DeepClone().AsObject(), 180_000, cancellationToken).ConfigureAwait(false);
            _threadId = ReadStr(res["thread"]?["id"]) ?? throw new InvalidOperationException("codex thread/start returned no thread.id");
        }

        return new AdapterOpened
        {
            ThreadId = _threadId,
            SupportsCompact = true,
            SupportsRewind = true,
            SupportsContextUsage = false,
            TurnRef = _turnRef,
        };
    }

    public async Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken)
    {
        var input = new JsonArray(new JsonObject
        {
            ["type"] = "text",
            ["text"] = request.Text,
            ["text_elements"] = new JsonArray(),
        });

        if (request.Busy && !string.IsNullOrEmpty(_turnId))
        {
            try
            {
                await CallRpcAsync("turn/steer", new JsonObject
                {
                    ["threadId"] = _threadId,
                    ["expectedTurnId"] = _turnId,
                    ["input"] = input.DeepClone(),
                }, 60_000, cancellationToken).ConfigureAwait(false);
                return "sent";
            }
            catch (TimeoutException)
            {
                throw;
            }
            catch (Exception)
            {
                // fall through to turn/start if steer is rejected
            }
        }

        var startParams = _turnParams.DeepClone().AsObject();
        startParams["threadId"] = _threadId;
        startParams["input"] = input;
        var res = await CallRpcAsync("turn/start", startParams, 60_000, cancellationToken).ConfigureAwait(false);
        var tid = ReadStr(res["turn"]?["id"]) ?? ReadStr(res["turnId"]);
        if (!string.IsNullOrEmpty(tid))
        {
            _turnId = tid;
            _turnRef = tid;
        }

        return "sent";
    }

    public async Task InterruptAsync(CancellationToken cancellationToken)
    {
        CancelPendingAsks();
        var targetTurn = _compacting?.TurnId ?? _turnId;
        if (!string.IsNullOrEmpty(targetTurn))
        {
            await CallRpcAsync("turn/interrupt", new JsonObject
            {
                ["threadId"] = _threadId,
                ["turnId"] = targetTurn,
            }, 60_000, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ReplyAsync(AdapterReplyRequest request, CancellationToken cancellationToken)
    {
        if (!_asks.TryRemove(request.AskId, out var pending))
        {
            return;
        }

        _reqToAsk.TryRemove(pending.RequestId, out _);

        switch (pending.Method)
        {
            case "item/commandExecution/requestApproval":
            case "item/fileChange/requestApproval":
                {
                    var choice = ReadStr(request.Reply) ?? "reject";
                    var decision = choice switch
                    {
                        "once" => "accept",
                        "always" => "acceptForSession",
                        _ => "decline",
                    };
                    WriteRpcResponse(pending.RequestId, new JsonObject { ["decision"] = decision });
                    if (decision == "decline" && request.Text is { Length: > 0 } followUp)
                    {
                        await SendAsync(new AdapterSendRequest { Text = followUp, Busy = true, Source = "answer" }, cancellationToken).ConfigureAwait(false);
                    }

                    break;
                }
            case "item/permissions/requestApproval":
                {
                    var choice = ReadStr(request.Reply) ?? "reject";
                    if (choice is "once" or "always")
                    {
                        WriteRpcResponse(pending.RequestId, new JsonObject
                        {
                            ["permissions"] = pending.Params["permissions"]?.DeepClone() ?? new JsonObject(),
                            ["scope"] = choice == "always" ? "session" : "turn",
                        });
                    }
                    else
                    {
                        WriteRpcResponse(pending.RequestId, new JsonObject { ["permissions"] = new JsonObject(), ["scope"] = "turn" });
                    }

                    break;
                }
            case "item/tool/requestUserInput":
                {
                    var answers = new JsonObject();
                    if (request.Reply is JsonArray arr)
                    {
                        for (var i = 0; i < pending.QuestionKeys.Count; i++)
                        {
                            var val = i < arr.Count ? ReadStr(arr[i]) : null;
                            var list = new JsonArray();
                            if (!string.IsNullOrEmpty(val))
                            {
                                list.Add(val);
                            }

                            answers[pending.QuestionKeys[i]] = new JsonObject { ["answers"] = list };
                        }
                    }
                    else if (request.Text is { Length: > 0 } text && pending.QuestionKeys.Count == 1)
                    {
                        answers[pending.QuestionKeys[0]] = new JsonObject { ["answers"] = new JsonArray(text) };
                    }
                    else if (ReadStr(request.Reply) is { Length: > 0 } single && single != "reject" && pending.QuestionKeys.Count > 0)
                    {
                        answers[pending.QuestionKeys[0]] = new JsonObject { ["answers"] = new JsonArray(single) };
                    }

                    WriteRpcResponse(pending.RequestId, new JsonObject { ["answers"] = answers });
                    break;
                }
        }
    }

    public async Task<AdapterCompacted?> CompactAsync(CancellationToken cancellationToken)
    {
        var state = new CompactState();
        _compacting = state;
        try
        {
            try
            {
                await CallRpcAsync("thread/compact/start", new JsonObject { ["threadId"] = _threadId }, 60_000, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException e) when (e.Message.Contains("unknown variant `thread/compact/start`", StringComparison.OrdinalIgnoreCase))
            {
                return new AdapterCompacted { Unsupported = true };
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(10));
            var after = await state.Done.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            return new AdapterCompacted { After = after };
        }
        finally
        {
            _compacting = null;
        }
    }

    public async Task<AdapterRewound?> RewindAsync(AdapterRewindRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await CallRpcAsync("thread/revert", new JsonObject
            {
                ["threadId"] = request.ThreadId,
                ["beforeTurnId"] = request.Ref,
            }, 60_000, cancellationToken).ConfigureAwait(false);
            return new AdapterRewound { ThreadId = request.ThreadId, Rewound = true };
        }
        catch (InvalidOperationException e) when (e.Message.Contains("turn not found", StringComparison.OrdinalIgnoreCase))
        {
            return new AdapterRewound { ThreadId = request.ThreadId, Rewound = true };
        }
        catch (TimeoutException)
        {
            throw;
        }
        catch (Exception e)
        {
            return new AdapterRewound { ThreadId = request.ThreadId, Rewound = false, Error = e.Message };
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        CancelPendingAsks();
        if (_readCts is not null)
        {
            await _readCts.CancelAsync().ConfigureAwait(false);
        }

        foreach (var kv in _pending)
        {
            kv.Value.TrySetCanceled();
        }

        _pending.Clear();
        _writer?.Dispose();
        _writer = null;

        if (_readTask is not null)
        {
            try
            {
                await _readTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        if (_proc is not null)
        {
            try
            {
                if (!_proc.HasExited)
                {
                    _proc.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
            }

            _proc.Dispose();
            _proc = null;
        }
    }

    public ValueTask DisposeAsync() => new(CloseAsync(CancellationToken.None));

    private async Task HandshakeAsync(CancellationToken ct)
    {
        var optOut = new JsonArray([.. QuietNotifications.Select(n => (JsonNode?)n)]);
        await CallRpcAsync("initialize", new JsonObject
        {
            ["clientInfo"] = new JsonObject { ["name"] = "aiflow-holder", ["title"] = "aiflow", ["version"] = "1.0.0" },
            ["capabilities"] = new JsonObject
            {
                ["experimentalApi"] = true,
                ["optOutNotificationMethods"] = optOut,
            },
        }, 60_000, ct).ConfigureAwait(false);
        WriteLine(new JsonObject { ["method"] = "initialized", ["params"] = new JsonObject() });
    }

    private async Task ReadLoopAsync(Stream stdout, CancellationToken ct)
    {
        string? exitError = null;
        try
        {
            using var reader = new StreamReader(stdout, new UTF8Encoding(false), leaveOpen: true);
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonObject? msg;
                try
                {
                    msg = JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException)
                {
                    continue;
                }

                if (msg is null)
                {
                    continue;
                }

                var hasMethod = msg["method"] is not null;
                var hasId = msg["id"] is not null;

                if (!hasMethod && hasId)
                {
                    var key = msg["id"]!.ToJsonString();
                    if (_pending.TryRemove(key, out var tcs))
                    {
                        if (msg["error"] is JsonObject errObj)
                        {
                            var errMsg = ReadStr(errObj["message"]) ?? errObj.ToJsonString();
                            tcs.TrySetException(new InvalidOperationException(errMsg));
                        }
                        else
                        {
                            tcs.TrySetResult(msg["result"] as JsonObject ?? []);
                        }
                    }

                    continue;
                }

                if (hasMethod && hasId)
                {
                    HandleServerRequest(msg["id"]!, ReadStr(msg["method"]) ?? string.Empty, msg["params"] as JsonObject ?? []);
                    continue;
                }

                if (hasMethod)
                {
                    HandleNotification(ReadStr(msg["method"]) ?? string.Empty, msg["params"] as JsonObject ?? []);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e)
        {
            exitError = e.Message;
        }

        if (_closed)
        {
            return;
        }

        var reason = exitError ?? "codex app-server exited unexpectedly";
        foreach (var kv in _pending)
        {
            kv.Value.TrySetException(new InvalidOperationException(reason));
        }

        _pending.Clear();
        CancelPendingAsks(notifyServer: false);
        _compacting?.Done.TrySetException(new InvalidOperationException(reason));
        if (_turnId is not null)
        {
            _turnId = null;
            _sink?.TurnEnded("error", reason, turnRef: _turnRef);
        }
    }

    private void HandleNotification(string method, JsonObject p)
    {
        switch (method)
        {
            case "turn/started":
                {
                    var tid = ReadStr(p["turn"]?["id"]) ?? ReadStr(p["turnId"]);
                    if (_compacting is not null)
                    {
                        _compacting.TurnId = tid;
                        return;
                    }

                    _turnId = tid;
                    _turnRef = tid;
                    _turnNum += 1;
                    _sink?.TurnStarted(tid);
                    break;
                }
            case "turn/completed":
                {
                    var turn = p["turn"] as JsonObject ?? [];
                    var tid = ReadStr(turn["id"]) ?? ReadStr(p["turnId"]);
                    var status = ReadStr(turn["status"]) ?? "completed";

                    if (_compacting is not null)
                    {
                        if (_compacting.TurnId is null || tid == _compacting.TurnId)
                        {
                            if (status == "failed")
                            {
                                _compacting.Done.TrySetException(new InvalidOperationException(ReadStr(turn["error"]?["message"]) ?? "compaction failed"));
                            }
                            else if (status == "interrupted")
                            {
                                _compacting.Done.TrySetException(new InvalidOperationException("сжатие прервано"));
                            }
                            else
                            {
                                _compacting.Done.TrySetResult(_compacting.After);
                            }
                        }

                        return;
                    }

                    if (!string.IsNullOrEmpty(_turnId) && !string.IsNullOrEmpty(tid) && tid != _turnId)
                    {
                        return;
                    }

                    CancelPendingAsks();
                    if (status == "failed")
                    {
                        var errObj = turn["error"] as JsonObject;
                        var msg = ReadStr(errObj?["message"]) ?? "codex turn failed";
                        var info = ReadStr(errObj?["codexErrorInfo"]);
                        if (info == "usageLimitExceeded")
                        {
                            _sink?.TurnEnded("error", msg, null, limit: new JsonObject(), limitKnown: true, turnRef: _turnRef);
                        }
                        else if (!string.IsNullOrEmpty(info))
                        {
                            _sink?.TurnEnded("error", msg, null, limit: null, limitKnown: true, turnRef: _turnRef);
                        }
                        else
                        {
                            _sink?.TurnEnded("error", msg, null, limit: null, limitKnown: false, turnRef: _turnRef);
                        }
                    }
                    else
                    {
                        _sink?.TurnEnded(status == "interrupted" ? "interrupted" : "stop", turnRef: _turnRef);
                    }

                    _turnId = null;
                    break;
                }
            case "item/started":
            case "item/completed":
                {
                    if (_compacting is not null)
                    {
                        return;
                    }

                    var completed = method == "item/completed";
                    if (p["item"] is JsonObject item)
                    {
                        EmitItem(item, completed);
                    }

                    break;
                }
            case "thread/tokenUsage/updated":
                HandleTokenUsage(p);
                break;
            case "account/rateLimits/updated":
                HandleRateLimitsUpdated(p);
                break;
            case "serverRequest/resolved":
                {
                    var reqKey = p["requestId"]?.ToJsonString();
                    if (reqKey is not null && _reqToAsk.TryRemove(reqKey, out var askId))
                    {
                        _asks.TryRemove(askId, out _);
                        _sink?.Answered(askId, "resolved");
                    }

                    break;
                }
        }
    }

    private void HandleServerRequest(JsonNode idNode, string method, JsonObject p)
    {
        var reqKey = idNode.ToJsonString();
        if (method == "mcpServer/elicitation/request")
        {
            WriteRpcResponse(reqKey, new JsonObject { ["action"] = "decline" });
            _sink?.Part(new JsonObject
            {
                ["kind"] = "system",
                ["id"] = $"elicit-{reqKey}",
                ["code"] = "elicitation_declined",
                ["text"] = "Declined MCP elicitation request",
            });
            return;
        }

        if (method is not ("item/commandExecution/requestApproval" or "item/fileChange/requestApproval" or "item/permissions/requestApproval" or "item/tool/requestUserInput"))
        {
            WriteRpcResponse(reqKey, null);
            _sink?.Part(new JsonObject
            {
                ["kind"] = "system",
                ["id"] = $"unsup-{reqKey}",
                ["code"] = "unsupported_request",
                ["text"] = $"Unsupported Codex server request: {method}",
            });
            return;
        }

        var askId = $"ask-{_turnNum}-{++_askCount}";
        var qKeys = new List<string>();
        JsonObject ask;

        if (method == "item/tool/requestUserInput")
        {
            var questions = new JsonArray();
            var rawQs = p["questions"] as JsonArray ?? [];
            foreach (var q in rawQs.OfType<JsonObject>())
            {
                var key = ReadStr(q["id"]) ?? ReadStr(q["question"]) ?? $"q{qKeys.Count}";
                qKeys.Add(key);
                var opts = new JsonArray();
                var explained = new JsonArray();
                foreach (var o in (q["options"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var label = ReadStr(o["label"]) ?? string.Empty;
                    if (label.Length > 0)
                    {
                        opts.Add(label);
                        if (ReadStr(o["description"]) is { Length: > 0 } desc)
                        {
                            explained.Add(new JsonObject { ["label"] = label, ["description"] = desc });
                        }
                    }
                }

                var qObj = new JsonObject
                {
                    ["key"] = key,
                    ["header"] = ReadStr(q["header"]) ?? string.Empty,
                    ["text"] = ReadStr(q["question"]) ?? string.Empty,
                    ["options"] = opts,
                    ["custom"] = q["isOther"]?.GetValueKind() == JsonValueKind.True,
                };
                if (explained.Count > 0)
                {
                    qObj["explained"] = explained;
                }

                questions.Add(qObj);
            }

            ask = new JsonObject
            {
                ["id"] = askId,
                ["kind"] = "question",
                ["text"] = string.Join("\n", questions.OfType<JsonObject>().Select(q => ReadStr(q["text"]) ?? string.Empty).Where(s => s.Length > 0)),
                ["options"] = questions.Count == 1 ? questions[0]!["options"]!.DeepClone() : new JsonArray(),
                ["questions"] = questions,
            };
        }
        else
        {
            var text = ReadStr(p["reason"]) ?? ReadStr(p["command"]) ?? method;
            ask = new JsonObject
            {
                ["id"] = askId,
                ["kind"] = "permission",
                ["text"] = text,
                ["options"] = new JsonArray("once", "always", "reject"),
            };
        }

        _asks[askId] = new PendingAsk(askId, reqKey, method, p.DeepClone().AsObject(), qKeys);
        _reqToAsk[reqKey] = askId;
        _sink?.Asked(ask);
    }

    private void CancelPendingAsks(bool notifyServer = true)
    {
        foreach (var (askId, pending) in _asks.ToArray())
        {
            if (!_asks.TryRemove(askId, out _))
            {
                continue;
            }

            _reqToAsk.TryRemove(pending.RequestId, out _);
            if (notifyServer)
            {
                try
                {
                    if (pending.Method is "item/commandExecution/requestApproval" or "item/fileChange/requestApproval")
                    {
                        WriteRpcResponse(pending.RequestId, new JsonObject { ["decision"] = "cancel" });
                    }
                    else if (pending.Method == "item/permissions/requestApproval")
                    {
                        WriteRpcResponse(pending.RequestId, new JsonObject { ["permissions"] = new JsonObject(), ["scope"] = "turn" });
                    }
                    else if (pending.Method == "item/tool/requestUserInput")
                    {
                        WriteRpcResponse(pending.RequestId, new JsonObject { ["answers"] = new JsonObject() });
                    }
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException)
                {
                }
            }

            _sink?.Answered(askId, "cancel");
        }
    }

    private void HandleTokenUsage(JsonObject p)
    {
        var usage = p["tokenUsage"] as JsonObject ?? p;
        var total = ParseTokens(usage["total"] as JsonObject);
        var last = ParseTokens(usage["last"] as JsonObject);
        var window = ReadLong(usage["modelContextWindow"]);
        var context = last.Input + last.CacheWrite > 0 ? last.Input + last.CacheWrite : last.Total;

        if (_compacting is not null)
        {
            _lastTotal = total;
            _compacting.After = context > 0 ? (int)context : null;
            return;
        }

        if (_baselineTurnId != _turnId)
        {
            _baselineTurnId = _turnId;
            _turnBaseline = _lastTotal ?? Minus(total, last);
        }

        _lastTotal = total;
        var baseline = _turnBaseline ?? new TokenCounts(0, 0, 0, 0, 0, 0);
        var delta = Minus(total, baseline);
        var evt = new JsonObject
        {
            ["kind"] = "usage",
            ["id"] = $"usage-{_turnId ?? "0"}-{total.Total}",
            ["input"] = delta.Input,
            ["output"] = Math.Max(0, delta.Output - delta.Reasoning),
            ["reasoning"] = delta.Reasoning,
            ["cache_read"] = delta.Cached,
            ["cache_write"] = delta.CacheWrite,
            ["cost"] = 0,
            ["context"] = context,
        };
        if (window > 0)
        {
            evt["window"] = window;
        }

        _sink?.Part(evt);
    }

    private void HandleRateLimitsUpdated(JsonObject p)
    {
        var snapshot = p["rateLimits"] as JsonObject ?? p;
        if (!IsCodexSubscriptionSnapshot(snapshot))
        {
            return;
        }

        var windows = ExtractLimitWindows(snapshot);
        if (windows.Count == 0)
        {
            return;
        }

        var changed = false;
        var nowIso = DateTimeOffset.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        foreach (var (id, pct, resetsAt) in windows)
        {
            var prev = _limits[id] as JsonObject;
            var prevPct = prev?["percent"]?.GetValueKind() == JsonValueKind.Number ? prev["percent"]!.GetValue<double>() : -1;
            var prevReset = prev?["resets_at"]?.GetValueKind() == JsonValueKind.Number ? prev["resets_at"]!.GetValue<long>() : -1;
            if (Math.Abs(prevPct - pct) > 0.001 || prevReset != resetsAt)
            {
                _limits[id] = new JsonObject
                {
                    ["percent"] = pct,
                    ["resets_at"] = resetsAt,
                    ["at"] = nowIso,
                };
                changed = true;
            }
        }

        if (changed)
        {
            _sink?.State(new JsonObject { ["rate_limits"] = _limits.DeepClone() });
        }
    }

    private void EmitItem(JsonObject item, bool completed)
    {
        var type = ReadStr(item["type"]) ?? string.Empty;
        var id = ReadStr(item["id"]) ?? Guid.NewGuid().ToString("N");

        switch (type)
        {
            case "agentMessage":
            case "plan":
                if (completed && ReadStr(item["text"])?.Trim() is { Length: > 0 } text)
                {
                    _sink?.Part(new JsonObject { ["kind"] = "text", ["id"] = id, ["text"] = text });
                }

                break;
            case "reasoning":
                if (completed)
                {
                    var parts = (item["summary"] as JsonArray ?? item["content"] as JsonArray ?? [])
                        .Select(n => ReadStr(n) ?? ReadStr(n?["text"]) ?? string.Empty)
                        .Where(s => s.Length > 0);
                    var rtext = string.Join("\n", parts).Trim();
                    if (rtext.Length > 0)
                    {
                        _sink?.Part(new JsonObject { ["kind"] = "reasoning", ["id"] = id, ["text"] = rtext });
                    }
                }

                break;
            case "commandExecution":
                {
                    var cmd = ReadStr(item["command"]) ?? "shell";
                    var exitCode = item["exitCode"]?.GetValueKind() == JsonValueKind.Number ? item["exitCode"]!.GetValue<int>() : 0;
                    var status = !completed ? "running" : exitCode != 0 ? "error" : "done";
                    _sink?.Part(new JsonObject
                    {
                        ["kind"] = "tool",
                        ["id"] = id,
                        ["name"] = "shell",
                        ["title"] = cmd.Length > 120 ? cmd[..117] + "..." : cmd,
                        ["input"] = new JsonObject { ["command"] = cmd, ["cwd"] = ReadStr(item["cwd"]) },
                        ["status"] = status,
                        ["output"] = ReadStr(item["aggregatedOutput"]) ?? string.Empty,
                    });
                    break;
                }
            case "fileChange":
                {
                    var diffs = new JsonArray();
                    foreach (var ch in (item["changes"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        var path = ReadStr(ch["path"]) ?? string.Empty;
                        var patch = ReadStr(ch["diff"]) ?? string.Empty;
                        var added = 0;
                        var removed = 0;
                        foreach (var l in patch.Split('\n'))
                        {
                            if (l.StartsWith('+') && !l.StartsWith("+++", StringComparison.Ordinal))
                            {
                                added++;
                            }
                            else if (l.StartsWith('-') && !l.StartsWith("---", StringComparison.Ordinal))
                            {
                                removed++;
                            }
                        }

                        if (path.Length > 0)
                        {
                            diffs.Add(new JsonObject { ["path"] = path, ["added"] = added, ["removed"] = removed, ["patch"] = patch });
                        }
                    }

                    var status = !completed ? "running" : ReadStr(item["status"]) == "failed" ? "error" : "done";
                    var tool = new JsonObject
                    {
                        ["kind"] = "tool",
                        ["id"] = id,
                        ["name"] = "apply_patch",
                        ["title"] = "apply_patch",
                        ["input"] = new JsonObject(),
                        ["status"] = status,
                        ["output"] = string.Empty,
                    };
                    if (diffs.Count > 0)
                    {
                        tool["diff"] = diffs;
                    }

                    _sink?.Part(tool);
                    break;
                }
            case "mcpToolCall":
                {
                    var server = ReadStr(item["server"]) ?? "mcp";
                    var toolName = ReadStr(item["tool"]) ?? "call";
                    var status = !completed ? "running" : item["error"] is not null ? "error" : "done";
                    _sink?.Part(new JsonObject
                    {
                        ["kind"] = "tool",
                        ["id"] = id,
                        ["name"] = $"{server}.{toolName}",
                        ["title"] = $"{server}.{toolName}",
                        ["input"] = item["arguments"]?.DeepClone() ?? new JsonObject(),
                        ["status"] = status,
                        ["output"] = ReadStr(item["error"]?["message"]) ?? item["result"]?.ToJsonString() ?? string.Empty,
                    });
                    break;
                }
            case "dynamicToolCall":
                {
                    var toolName = ReadStr(item["tool"]) ?? "tool";
                    var status = !completed ? "running" : item["success"]?.GetValueKind() == JsonValueKind.False ? "error" : "done";
                    var output = string.Join("\n", (item["contentItems"] as JsonArray ?? [])
                        .OfType<JsonObject>()
                        .Select(c => ReadStr(c["text"]) ?? string.Empty)
                        .Where(s => s.Length > 0));
                    _sink?.Part(new JsonObject
                    {
                        ["kind"] = "tool",
                        ["id"] = id,
                        ["name"] = toolName,
                        ["title"] = toolName,
                        ["input"] = item["arguments"]?.DeepClone() ?? new JsonObject(),
                        ["status"] = status,
                        ["output"] = output,
                    });
                    break;
                }
            case "webSearch":
                {
                    var query = ReadStr(item["query"]) ?? "web_search";
                    _sink?.Part(new JsonObject
                    {
                        ["kind"] = "tool",
                        ["id"] = id,
                        ["name"] = "web_search",
                        ["title"] = query,
                        ["input"] = new JsonObject { ["query"] = query },
                        ["status"] = completed ? "done" : "running",
                        ["output"] = string.Empty,
                    });
                    break;
                }
            case "contextCompaction":
                if (completed)
                {
                    _sink?.Part(new JsonObject
                    {
                        ["kind"] = "system",
                        ["id"] = id,
                        ["code"] = "context_compaction",
                        ["text"] = "Codex compacted the context",
                    });
                }

                break;
        }
    }

    /// <summary>
    /// Runs a standalone 15s-bounded <c>codex app-server</c> JSON-RPC probe (<c>account/read</c> +
    /// <c>account/rateLimits/read</c>) for <see cref="CliCodexPlugin.LimitsAsync"/>.
    /// </summary>
    public static async Task<CliLimitsResult> ReadLimitsAsync(
        IReadOnlyList<string> serveArgv,
        string cwd,
        IReadOnlyDictionary<string, string>? env,
        CancellationToken cancellationToken,
        int deadlineMs = 15_000)
    {
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadlineCts.CancelAfter(deadlineMs);
        var ct = deadlineCts.Token;

        using var proc = StartProcess(serveArgv, cwd, env);
        try
        {
            await using var writer = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(proc.StandardOutput.BaseStream, new UTF8Encoding(false), leaveOpen: true);

            return await ReadLimitsOverStreamsAsync(writer, reader, ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
            }
        }
    }

    internal static async Task<CliLimitsResult> ReadLimitsOverStreamsAsync(StreamWriter writer, StreamReader reader, CancellationToken ct)
    {
        long seq = 0;

        async Task<(JsonObject? Result, JsonObject? Error)> RpcAsync(string method, JsonObject p)
        {
            var id = Interlocked.Increment(ref seq);
            await writer.WriteLineAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = p }.ToJsonString()).ConfigureAwait(false);
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonObject? msg;
                try
                {
                    msg = JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException)
                {
                    continue;
                }

                if (msg?["id"] is JsonValue iv && iv.TryGetValue(out long rid) && rid == id)
                {
                    return (msg["result"] as JsonObject, msg["error"] as JsonObject);
                }
            }

            throw new InvalidOperationException("codex app-server closed before answering " + method);
        }

        var (_, initErr) = await RpcAsync("initialize", new JsonObject
        {
            ["clientInfo"] = new JsonObject { ["name"] = "aiflow-holder", ["title"] = "aiflow", ["version"] = "1.0.0" },
            ["capabilities"] = new JsonObject { ["experimentalApi"] = true },
        }).ConfigureAwait(false);
        if (initErr is not null)
        {
            return new CliLimitsResult { Provider = "codex", State = "unavailable", Source = "codex_app_server", Error = ReadStr(initErr["message"]) };
        }

        await writer.WriteLineAsync(new JsonObject { ["method"] = "initialized", ["params"] = new JsonObject() }.ToJsonString()).ConfigureAwait(false);

        var (acctRes, acctErr) = await RpcAsync("account/read", []).ConfigureAwait(false);
        if (acctErr is not null)
        {
            return new CliLimitsResult { Provider = "codex", State = "unavailable", Source = "codex_app_server", Error = ReadStr(acctErr["message"]) };
        }

        var acct = acctRes?["account"] as JsonObject;
        if (acct is null)
        {
            return new CliLimitsResult { Provider = "codex", State = "no_login", Source = "codex_app_server" };
        }

        var acctType = ReadStr(acct["type"]);
        if (acctType != "chatgpt")
        {
            return new CliLimitsResult { Provider = "codex", State = "no_limits", Source = "codex_app_server" };
        }

        var plan = FormatPlan(ReadStr(acct["planType"]));
        var userId = ReadStr(acctRes?["userId"]);

        var (limRes, limErr) = await RpcAsync("account/rateLimits/read", new JsonObject { ["excludeResetCreditDetails"] = true }).ConfigureAwait(false);
        if (limErr is not null)
        {
            var reason = ReadStr(limErr["data"]?["reason"]);
            return new CliLimitsResult
            {
                Provider = "codex",
                State = reason == "usageUnavailable" ? "unavailable" : "unavailable",
                Plan = plan,
                AccountId = null,
                UserId = userId,
                Source = "codex_app_server",
                Error = ReadStr(limErr["message"]),
            };
        }

        var accountId = ReadStr(limRes?["accountId"]);
        var snapshot = (limRes?["rateLimitsByLimitId"] as JsonObject)?["codex"] as JsonObject
            ?? limRes?["rateLimits"] as JsonObject;
        if (snapshot is null || !IsCodexSubscriptionSnapshot(snapshot))
        {
            return new CliLimitsResult
            {
                Provider = "codex",
                State = "unavailable",
                Plan = plan,
                AccountId = accountId,
                UserId = userId,
                Source = "codex_app_server",
            };
        }

        plan ??= FormatPlan(ReadStr(snapshot["planType"]));

        var rawWindows = ExtractLimitWindows(snapshot);
        var windows = rawWindows.Select(w => new CliLimitWindow
        {
            Key = w.Id,
            UsedPercent = w.Percent,
            ResetsAt = w.ResetsAt > 0
                ? DateTimeOffset.FromUnixTimeSeconds(w.ResetsAt).UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
                : null,
            NotStarted = w.Percent <= 0 && w.ResetsAt <= 0,
        }).ToList();

        return new CliLimitsResult
        {
            Provider = "codex",
            State = "ok",
            Plan = plan,
            AccountId = accountId,
            UserId = userId,
            Source = "codex_app_server",
            FetchedAt = DateTimeOffset.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            Windows = windows,
            Complete = true,
        };
    }

    internal static bool IsCodexSubscriptionSnapshot(JsonObject snapshot)
    {
        var limitId = ReadStr(snapshot["limitId"]);
        return (limitId is null or "codex")
            && (snapshot.ContainsKey("primary") || snapshot.ContainsKey("secondary"));
    }

    internal static List<(string Id, double Percent, long ResetsAt)> ExtractLimitWindows(JsonObject snapshot)
    {
        var result = new List<(string, double, long)>();
        foreach (var node in new[] { snapshot["primary"], snapshot["secondary"] })
        {
            if (node is not JsonObject w)
            {
                continue;
            }

            if (w["usedPercent"] is not JsonValue pv || pv.GetValueKind() != JsonValueKind.Number || !pv.TryGetValue(out double pct) || !double.IsFinite(pct))
            {
                continue;
            }

            var mins = ReadLong(w["windowDurationMins"]);
            string? id = Math.Abs(mins - 300) <= 15 ? "five_hour"
                : Math.Abs(mins - 10_080) <= 504 ? "week"
                : null;
            if (id is null)
            {
                continue;
            }

            var resetsAt = ReadLong(w["resetsAt"]);
            if (pct > 0 && resetsAt <= 0)
            {
                continue;
            }

            if (resetsAt < 0 || resetsAt > 253402300799)
            {
                continue;
            }

            result.Add((id, Math.Clamp(pct, 0, 100), resetsAt));
        }

        return result;
    }

    private static string? FormatPlan(string? raw) => raw?.ToLowerInvariant() switch
    {
        "free" => "Free",
        "go" => "Go",
        "plus" => "Plus",
        "pro" => "Pro",
        "team" => "Team",
        "business" => "Business",
        "enterprise" => "Enterprise",
        "edu" => "Edu",
        { Length: > 0 } other => other,
        _ => null,
    };

    private async Task<JsonObject> CallRpcAsync(string method, JsonObject p, int timeoutMs, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var key = id.ToString(CultureInfo.InvariantCulture);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[key] = tcs;
        WriteLine(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = p });

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        try
        {
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _pending.TryRemove(key, out _);
            throw new TimeoutException($"{method}: no answer in {timeoutMs / 1000} s");
        }
    }

    private void WriteRpcResponse(string rawIdJson, JsonNode? result)
    {
        var idNode = JsonNode.Parse(rawIdJson);
        WriteLine(new JsonObject { ["id"] = idNode, ["result"] = result });
    }

    private void WriteLine(JsonObject obj)
    {
        var text = obj.ToJsonString();
        lock (_writeGate)
        {
            _writer?.WriteLine(text);
        }
    }

    private static Process StartProcess(IReadOnlyList<string> argv, string cwd, IReadOnlyDictionary<string, string>? env)
    {
        var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = argv[0],
            WorkingDirectory = Directory.Exists(cwd) ? cwd : Environment.CurrentDirectory,
            RedirectStandardInput = true,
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

        if (!proc.Start())
        {
            throw new InvalidOperationException($"failed to start {argv[0]}");
        }

        return proc;
    }

    private static TokenCounts ParseTokens(JsonObject? obj) => obj is null
        ? new TokenCounts(0, 0, 0, 0, 0, 0)
        : new TokenCounts(
            ReadLong(obj["inputTokens"]),
            ReadLong(obj["outputTokens"]),
            ReadLong(obj["reasoningOutputTokens"]),
            ReadLong(obj["cachedInputTokens"]),
            ReadLong(obj["cacheWriteInputTokens"]),
            ReadLong(obj["totalTokens"]));

    private static TokenCounts Minus(TokenCounts a, TokenCounts b) => new(
        Math.Max(0, a.Input - b.Input),
        Math.Max(0, a.Output - b.Output),
        Math.Max(0, a.Reasoning - b.Reasoning),
        Math.Max(0, a.Cached - b.Cached),
        Math.Max(0, a.CacheWrite - b.CacheWrite),
        Math.Max(0, a.Total - b.Total));

    private static string? ReadStr(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static long ReadLong(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out long n) ? n : 0;
}
