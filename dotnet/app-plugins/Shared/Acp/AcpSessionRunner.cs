using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Plugin.Cli;

namespace Aiflow.Plugins.Shared.Acp;

internal sealed partial class AcpSessionRunner(AcpAdapterOptions options) : ISessionAdapter
{
    public const int Protocol = 1;
    private const int AuthRequired = -32000;
    private const int NotFound = -32002;
    private const int MethodNotFound = -32601;

    private static readonly TimeSpan InitializeTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SessionTimeout = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan AuthenticateTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CompactTimeout = TimeSpan.FromMinutes(3);

    private readonly AcpAdapterOptions _options = options;
    private readonly string _runId = Guid.NewGuid().ToString("N")[..8];
    private readonly Lock _gate = new();
    private readonly Lock _writeGate = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pendingRpc = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _incomingCancel = new(StringComparer.Ordinal);
    private readonly Queue<PendingAsk> _asks = new();
    private readonly Queue<QueuedMessage> _queue = new();
    private readonly Dictionary<string, ToolState> _tools = new(StringComparer.Ordinal);

    private Process? _process;
    private StreamWriter? _stdin;
    private Task? _stdoutTask;
    private Task? _stderrTask;
    private readonly StringBuilder _stderrTail = new();
    private long _nextRpcId;

    private IAdapterSink? _sink;
    private JsonObject? _launch;
    private JsonObject? _config;
    private string _session = string.Empty;
    private bool _live;
    private bool _prompting;
    private bool _compacting;
    private long? _compactAfter;
    private HashSet<string>? _availableCommands;
    private int _openPrompts;
    private Exception? _failure;
    private bool _cancelling;
    private bool _closed;
    private bool _gone;
    private PendingAsk? _raised;
    private int _turn;
    private int _askCount;
    private int _partCount;
    private ChunkBuffer? _buffer;
    private bool _prefaceDue;
    private double _cost;
    private double _costBefore;
    private long _turnContext;
    private long _turnWindow;
    private AcpUsage? _turnUsage;
    private AcpUsage? _responseUsage;

    private sealed class PendingAsk
    {
        public required string Id { get; init; }
        public required string Kind { get; init; }
        public required JsonObject Ask { get; init; }
        public required Func<IReadOnlyList<string>, string?, JsonNode?> Answer { get; init; }
        public required JsonNode? Cancelled { get; init; }
        public required TaskCompletionSource<JsonNode?> Tcs { get; init; }
    }

    private sealed class QueuedMessage
    {
        public required string Text { get; init; }
        public required string Source { get; init; }
        public required bool Logged { get; init; }
    }

    private sealed class ToolState
    {
        public required string Id { get; init; }
        public string Name { get; set; } = "other";
        public string Title { get; set; } = string.Empty;
        public string Status { get; set; } = "pending";
        public JsonNode Input { get; set; } = new JsonObject();
        public string Output { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public List<JsonObject> Diff { get; set; } = [];
        public string Written { get; set; } = string.Empty;
    }

    private sealed class ChunkBuffer
    {
        public required string Kind { get; init; }
        public required string Message { get; init; }
        public StringBuilder Text { get; } = new();
    }

    private sealed class RpcErrorException : Exception
    {
        public RpcErrorException(int code, string message, JsonNode? data)
            : base(FormatError(message, data)) => Code = code;

        public RpcErrorException(int code, string message, Exception inner)
            : base(message, inner) => Code = code;

        public int Code { get; }

        private static string FormatError(string message, JsonNode? data)
        {
            string? details = null;
            if (data is JsonValue dv && dv.GetValueKind() == JsonValueKind.String)
            {
                details = dv.GetValue<string>();
            }
            else if (data is JsonObject dobj)
            {
                details = AsString(dobj["details"]) ?? AsString(dobj["message"]);
            }

            return !string.IsNullOrEmpty(details) && !message.Contains(details, StringComparison.Ordinal)
                ? $"{message}: {details}"
                : message;
        }
    }

    private sealed class AcpHostBridge(AcpSessionRunner owner) : IAcpHost
    {
        public Task<JsonNode?> AskAsync(
            JsonObject ask,
            Func<IReadOnlyList<string>, string?, JsonNode?> answer,
            JsonNode? cancelled,
            CancellationToken cancellationToken = default) =>
            owner.AskAsync(ask, answer, cancelled, cancellationToken);

        public void Plan(JsonArray entries, string? text = null) => owner.EmitPlan(entries, text);
    }

    /// <summary>Normalizes <c>mcp_servers</c> so each server's <c>env</c> is an ACP <c>[{ "name", "value" }]</c> array.</summary>
    public static JsonArray NormalizeMcpServers(JsonNode? raw)
    {
        var result = new JsonArray();
        if (raw is not JsonArray arr)
        {
            return result;
        }

        foreach (var item in arr.OfType<JsonObject>())
        {
            var name = AsString(item["name"]) ?? string.Empty;
            var command = AsString(item["command"]) ?? string.Empty;
            var args = new JsonArray();
            if (item["args"] is JsonArray argArr)
            {
                foreach (var a in argArr)
                {
                    if (AsString(a) is { } s)
                    {
                        args.Add(s);
                    }
                }
            }

            var env = new JsonArray();
            if (item["env"] is JsonArray envArr)
            {
                foreach (var e in envArr.OfType<JsonObject>())
                {
                    var k = AsString(e["name"]) ?? string.Empty;
                    if (k.Length > 0)
                    {
                        env.Add(new JsonObject
                        {
                            ["name"] = k,
                            ["value"] = AcpElicitation.Str(e["value"]),
                        });
                    }
                }
            }
            else if (item["env"] is JsonObject envObj)
            {
                foreach (var (k, v) in envObj)
                {
                    if (k.Length > 0)
                    {
                        env.Add(new JsonObject
                        {
                            ["name"] = k,
                            ["value"] = AcpElicitation.Str(v),
                        });
                    }
                }
            }

            result.Add(new JsonObject
            {
                ["name"] = name,
                ["command"] = command,
                ["args"] = args,
                ["env"] = env,
            });
        }

        return result;
    }

    public async Task<AdapterOpened> OpenAsync(AdapterOpenRequest request, IAdapterSink sink, CancellationToken cancellationToken)
    {
        _sink = sink;
        _launch = request.Launch;
        _config = request.Config;
        _prefaceDue = request.AdapterState?["preface_due"]?.GetValueKind() == JsonValueKind.True;
        _cost = _costBefore = NumDouble(request.AdapterState?["cost"]);

        var argv = ReadArgv(request.Config?["serve_argv"]) ?? ReadArgv(request.Launch?["serve_argv"]);
        if (argv is not { Count: > 0 })
        {
            throw new InvalidOperationException($"{_options.Name}: missing serve_argv in adapter config");
        }

        StartProcess(argv, request.Cwd, request.Env);

        var init = await CallAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = Protocol,
            ["clientCapabilities"] = new JsonObject
            {
                ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false },
                ["terminal"] = false,
                ["elicitation"] = new JsonObject { ["form"] = new JsonObject() },
            },
            ["clientInfo"] = new JsonObject { ["name"] = "takt-holder", ["version"] = "1.0" },
        }, InitializeTimeout, cancellationToken).ConfigureAwait(false);

        var proto = (int)NumLong(init["protocolVersion"]);
        if (proto != Protocol)
        {
            throw new InvalidOperationException($"{_options.Name} speaks ACP version {proto}; this adapter needs version {Protocol}");
        }

        var methods = (init["authMethods"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var agentCaps = init["agentCapabilities"] as JsonObject;
        var sessionCaps = agentCaps?["sessionCapabilities"] as JsonObject;
        var canResume = _options.Resumes && sessionCaps?["resume"] is not null && sessionCaps["resume"]?.GetValueKind() != JsonValueKind.False;
        var canLoad = agentCaps?["loadSession"]?.GetValueKind() == JsonValueKind.True;
        var mcpServers = NormalizeMcpServers(request.Launch?["mcp_servers"] ?? request.Config?["mcp_servers"]);

        string? lost = null;
        if (!string.IsNullOrEmpty(request.ThreadId))
        {
            if (canResume || canLoad)
            {
                try
                {
                    var method = canResume ? "session/resume" : "session/load";
                    var opened = await LoggedInAsync(methods, method, () => new JsonObject
                    {
                        ["sessionId"] = request.ThreadId,
                        ["cwd"] = request.Cwd,
                        ["mcpServers"] = mcpServers.DeepClone(),
                    }, cancellationToken).ConfigureAwait(false);
                    await Task.Yield();
                    await SetUpAsync(request.ThreadId, opened, cancellationToken).ConfigureAwait(false);
                    lock (_gate)
                    {
                        _session = request.ThreadId;
                        _live = true;
                    }

                    return new AdapterOpened
                    {
                        ThreadId = request.ThreadId,
                        MidTurn = _options.Steers ? null : "never",
                        SupportsCompact = !string.IsNullOrEmpty(_options.CompactCommand),
                    };
                }
                catch (RpcErrorException e) when (e.Code == NotFound)
                {
                    lost = $"{_options.Name} no longer has the session {request.ThreadId}";
                }
            }
            else
            {
                lost = $"{_options.Name} cannot continue a session";
            }
        }

        var created = await LoggedInAsync(methods, "session/new", () => new JsonObject
        {
            ["cwd"] = request.Cwd,
            ["mcpServers"] = mcpServers.DeepClone(),
        }, cancellationToken).ConfigureAwait(false);
        var sessionId = AsString(created["sessionId"])
            ?? throw new InvalidOperationException($"{_options.Name}: session/new returned no sessionId");
        await SetUpAsync(sessionId, created, cancellationToken).ConfigureAwait(false);

        var prefaceDue = !string.IsNullOrEmpty(PrefaceOf());
        lock (_gate)
        {
            _session = sessionId;
            _live = true;
            _cost = _costBefore = 0;
            _prefaceDue = prefaceDue;
        }

        _sink.State(new JsonObject { ["preface_due"] = prefaceDue, ["cost"] = 0 });
        if (lost is not null)
        {
            _sink.Part(new JsonObject
            {
                ["kind"] = "system",
                ["code"] = "resume_unsupported",
                ["text"] = $"{lost}: a new session started without the earlier conversation",
            });
        }

        return new AdapterOpened
        {
            ThreadId = sessionId,
            MidTurn = _options.Steers ? null : "never",
            SupportsCompact = !string.IsNullOrEmpty(_options.CompactCommand),
        };
    }

    public Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_options.Steers && _prompting && !_cancelling)
            {
                FirePromptLocked(request.Text, steering: true);
                return Task.FromResult("sent");
            }

            if (request.Busy || _prompting)
            {
                _queue.Enqueue(new QueuedMessage { Text = request.Text, Source = request.Source, Logged = false });
                return Task.FromResult("queued");
            }

            StartTurnLocked(request.Text);
            return Task.FromResult("sent");
        }
    }

    public async Task<AdapterCompacted?> CompactAsync(CancellationToken cancellationToken)
    {
        var command = _options.CompactCommand;
        if (string.IsNullOrEmpty(command))
        {
            return null;
        }

        string session;
        lock (_gate)
        {
            if (!_live || _closed || _gone)
            {
                throw new InvalidOperationException($"{_options.Name}: session is not active");
            }

            if (_prompting || _compacting)
            {
                throw new InvalidOperationException($"{_options.Name}: a turn or compaction is already in progress");
            }

            var cmdName = command.TrimStart('/');
            if (_availableCommands is not null && !_availableCommands.Contains(cmdName))
            {
                return new AdapterCompacted { Unsupported = true };
            }

            _compacting = true;
            _compactAfter = null;
            session = _session;
        }

        try
        {
            var response = await CallAsync("session/prompt", new JsonObject
            {
                ["sessionId"] = session,
                ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = command }),
            }, CompactTimeout, cancellationToken).ConfigureAwait(false);

            if (AsString(response["stopReason"]) == "cancelled")
            {
                throw new InvalidOperationException("compaction cancelled");
            }

            await Task.Delay(20, CancellationToken.None).ConfigureAwait(false);
            int? after;
            lock (_gate)
            {
                after = _compactAfter is long a and > 0 ? (int)Math.Min(a, int.MaxValue) : null;
            }

            return new AdapterCompacted { After = after };
        }
        finally
        {
            lock (_gate)
            {
                _compacting = false;
            }
        }
    }

    public Task InterruptAsync(CancellationToken cancellationToken)
    {
        string session;
        lock (_gate)
        {
            if (!_prompting && !_compacting)
            {
                return Task.CompletedTask;
            }

            _cancelling = true;
            session = _session;
        }

        CancelAsks();
        SendNotification("session/cancel", new JsonObject { ["sessionId"] = session });
        return Task.CompletedTask;
    }

    public Task ReplyAsync(AdapterReplyRequest request, CancellationToken cancellationToken)
    {
        PendingAsk? pending;
        List<PendingAsk> withdrawnQuestions = [];
        lock (_gate)
        {
            if (_raised is null || _raised.Id != request.AskId)
            {
                throw new InvalidOperationException($"the ask {request.AskId} is no longer pending");
            }

            pending = _raised;
            _raised = null;
            if (request.Text == AcpElicitation.Withdrawn)
            {
                var remaining = new Queue<PendingAsk>();
                while (_asks.Count > 0)
                {
                    var next = _asks.Dequeue();
                    if (next.Kind == "question")
                    {
                        withdrawnQuestions.Add(next);
                    }
                    else
                    {
                        remaining.Enqueue(next);
                    }
                }

                while (remaining.Count > 0)
                {
                    _asks.Enqueue(remaining.Dequeue());
                }
            }
        }

        var replyList = ExtractReplyList(request.Reply);
        pending.Tcs.TrySetResult(pending.Answer(replyList, request.Text));
        foreach (var q in withdrawnQuestions)
        {
            q.Tcs.TrySetResult(q.Answer(replyList, request.Text));
        }

        _ = Task.Run(RaiseNextAsk);
        return Task.CompletedTask;
    }

    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        List<QueuedMessage> undelivered;
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            undelivered = [.. _queue];
            _queue.Clear();
        }

        CancelAsks();
        foreach (var msg in undelivered)
        {
            _sink?.Part(new JsonObject
            {
                ["kind"] = "system",
                ["code"] = "message_not_delivered",
                ["text"] = $"the session ended before this message was sent: {msg.Text}",
            });
        }

        await Task.Delay(10, CancellationToken.None).ConfigureAwait(false);
        StopProcess();
    }

    public ValueTask DisposeAsync()
    {
        StopProcess();
        return ValueTask.CompletedTask;
    }

    private void StartProcess(List<string> argv, string cwd, IReadOnlyDictionary<string, string>? env)
    {
        var psi = new ProcessStartInfo
        {
            FileName = argv[0],
            WorkingDirectory = Directory.Exists(cwd) ? cwd : Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            CreateNoWindow = true,
        };
        for (var i = 1; i < argv.Count; i++)
        {
            psi.ArgumentList.Add(argv[i]);
        }

        if (env is not null)
        {
            foreach (var (k, v) in env)
            {
                psi.Environment[k] = v;
            }
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.Start();
        _process = process;
        _stdin = process.StandardInput;
        _stderrTask = Task.Factory.StartNew(
            () => ReadStderr(process.StandardError),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        _stdoutTask = Task.Factory.StartNew(
            () => ReadStdout(process),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private void StopProcess()
    {
        var proc = _process;
        _process = null;
        if (proc is null)
        {
            return;
        }

        try
        {
            _stdin?.Dispose();
        }
        catch (Exception)
        {
        }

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

        try
        {
            proc.Dispose();
        }
        catch (Exception)
        {
        }
    }

    private void ReadStderr(StreamReader stderr)
    {
        var buffer = new char[1024];
        try
        {
            int n;
            while ((n = stderr.Read(buffer, 0, buffer.Length)) > 0)
            {
                lock (_stderrTail)
                {
                    _stderrTail.Append(buffer, 0, n);
                    if (_stderrTail.Length > 2000)
                    {
                        _stderrTail.Remove(0, _stderrTail.Length - 1000);
                    }
                }
            }
        }
        catch (Exception)
        {
        }
    }

    private string StderrTail(int max)
    {
        lock (_stderrTail)
        {
            var s = _stderrTail.ToString().Trim();
            return s.Length > max ? s[^max..] : s;
        }
    }

    private void ReadStdout(Process process)
    {
        try
        {
            while (process.StandardOutput.ReadLine() is { } line)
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
                    continue; // skip non-JSON banner lines
                }

                if (msg is null)
                {
                    continue;
                }

                var method = AsString(msg["method"]);
                var hasId = msg.ContainsKey("id") && msg["id"] is not null;
                if (method is null && hasId)
                {
                    if (TryGetLong(msg["id"], out var rpcId) && _pendingRpc.TryRemove(rpcId, out var tcs))
                    {
                        tcs.TrySetResult(msg);
                    }
                }
                else if (method is not null && hasId)
                {
                    var reqId = msg["id"]!.DeepClone();
                    var reqParams = msg["params"] as JsonObject ?? new JsonObject();
                    _ = HandleIncomingRequestAsync(reqId, method, reqParams);
                }
                else if (method is not null)
                {
                    var notifParams = msg["params"] as JsonObject ?? new JsonObject();
                    HandleNotification(method, notifParams);
                }
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            try
            {
                process.WaitForExit(5000);
            }
            catch (Exception)
            {
            }

            if (_stderrTask is not null)
            {
                try
                {
                    _stderrTask.Wait(TimeSpan.FromSeconds(1));
                }
                catch (Exception)
                {
                }
            }

            var code = 0;
            try
            {
                code = process.ExitCode;
            }
            catch (Exception)
            {
            }

            var tail = StderrTail(500);
            var exitErr = new InvalidOperationException($"{_options.Name} exited (code {code})" + (tail.Length > 0 ? $": {tail}" : string.Empty));
            bool wasPrompting;
            bool wasClosed;
            lock (_gate)
            {
                _gone = true;
                wasPrompting = _prompting;
                wasClosed = _closed;
                _prompting = false;
                _openPrompts = 0;
            }

            foreach (var kv in _pendingRpc)
            {
                if (_pendingRpc.TryRemove(kv.Key, out var tcs))
                {
                    tcs.TrySetException(exitErr);
                }
            }

            CancelAsks();
            if (wasPrompting && !wasClosed)
            {
                FlushBuffer();
                _sink?.TurnEnded("error", exitErr.Message);
            }
        }
    }

    private async Task HandleIncomingRequestAsync(JsonNode id, string method, JsonObject paramsObj)
    {
        var key = id.ToJsonString();
        using var cts = new CancellationTokenSource();
        _incomingCancel[key] = cts;
        try
        {
            JsonNode? result;
            if (method == "session/request_permission")
            {
                result = await HandlePermissionAsync(paramsObj, cts.Token).ConfigureAwait(false);
            }
            else if (method == "elicitation/create")
            {
                result = await AcpElicitation.HandleAsync(paramsObj, new AcpHostBridge(this), cts.Token).ConfigureAwait(false);
            }
            else if (_options.Extensions is not null && _options.Extensions.TryGetValue(method, out var ext))
            {
                result = await ext(paramsObj, new AcpHostBridge(this), cts.Token).ConfigureAwait(false);
            }
            else
            {
                WriteRpc(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = MethodNotFound, ["message"] = $"Method not found: {method}" },
                });
                return;
            }

            WriteRpc(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id.DeepClone(),
                ["result"] = result?.DeepClone() ?? new JsonObject(),
            });
        }
        catch (Exception e)
        {
            WriteRpc(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id.DeepClone(),
                ["error"] = new JsonObject { ["code"] = -32603, ["message"] = e.Message },
            });
        }
        finally
        {
            _incomingCancel.TryRemove(key, out _);
        }
    }

    private void HandleNotification(string method, JsonObject paramsObj)
    {
        if (method == "session/update")
        {
            OnUpdate(paramsObj);
            return;
        }

        if (method == "$/cancel_request")
        {
            var reqId = paramsObj["requestId"] ?? paramsObj["id"];
            if (reqId is not null && _incomingCancel.TryGetValue(reqId.ToJsonString(), out var cts))
            {
                cts.Cancel();
            }

            return;
        }

        if (_options.Extensions is not null && _options.Extensions.TryGetValue(method, out var ext))
        {
            _ = Task.Run(() => ext(paramsObj, new AcpHostBridge(this), CancellationToken.None));
        }
    }

    private void StartTurnLocked(string text)
    {
        _turn++;
        _prompting = true;
        _cancelling = false;
        _failure = null;
        _costBefore = _cost;
        _turnContext = 0;
        _turnWindow = 0;
        _turnUsage = null;
        _responseUsage = null;
        _tools.Clear();
        _buffer = null;
        FirePromptLocked(text, steering: false);
    }

    private void FirePromptLocked(string text, bool steering)
    {
        _openPrompts++;
        var words = _options.FormatPrompt is not null ? _options.FormatPrompt(text, _launch) : text;
        var clearPreface = false;
        if (_prefaceDue)
        {
            words = (PrefaceOf() ?? string.Empty) + words;
            _prefaceDue = false;
            clearPreface = true;
        }

        var session = _session;
        if (clearPreface)
        {
            _sink?.State(new JsonObject { ["preface_due"] = false });
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var response = await SendRequestRawAsync("session/prompt", new JsonObject
                {
                    ["sessionId"] = session,
                    ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = words }),
                }, CancellationToken.None).ConfigureAwait(false);
                await Task.Delay(5).ConfigureAwait(false);
                OnPromptResponded(response, null, steering, text);
            }
            catch (Exception e)
            {
                await Task.Delay(5).ConfigureAwait(false);
                OnPromptResponded(null, e, steering, text);
            }
        });
    }

    private void OnPromptResponded(JsonObject? response, Exception? error, bool steering, string text)
    {
        var finalUsage = AcpUsageHelper.Parse(response?["usage"]);
        var shouldFinish = false;
        Exception? finishError = null;
        lock (_gate)
        {
            if (finalUsage is not null)
            {
                _responseUsage = finalUsage;
            }

            if (error is not null)
            {
                if (!steering)
                {
                    _failure = error;
                }
                else if (!_closed && !_gone)
                {
                    _sink?.Part(new JsonObject
                    {
                        ["kind"] = "system",
                        ["code"] = "message_not_delivered",
                        ["text"] = $"{_options.Name}: {Explained(error)}: {text}",
                    });
                }
            }

            _openPrompts--;
            if (_openPrompts <= 0)
            {
                _openPrompts = 0;
                shouldFinish = true;
                finishError = _failure;
            }
        }

        if (shouldFinish)
        {
            FinishTurn(response, finishError);
        }
    }

    private void FinishTurn(JsonObject? response, Exception? error)
    {
        bool closedOrGone;
        bool stopped;
        List<ToolState> activeTools;
        AcpUsage? responseUsage;
        QueuedMessage? next = null;

        lock (_gate)
        {
            _prompting = false;
            closedOrGone = _closed || (error is not null && _gone);
            if (closedOrGone)
            {
                return;
            }

            stopped = _cancelling || AsString(response?["stopReason"]) == "cancelled";
            activeTools = [.. _tools.Values.Where(t => t.Status is "pending" or "in_progress")];
            responseUsage = _responseUsage;
        }

        FlushBuffer();
        CancelAsks();

        foreach (var tool in activeTools)
        {
            tool.Status = error is not null || stopped ? "failed" : "completed";
            WriteTool(tool);
        }

        if (responseUsage is not null)
        {
            EmitUsage(responseUsage);
        }

        if (error is not null)
        {
            _sink?.TurnEnded("error", $"{_options.Name}: {Explained(error)}");
        }
        else if (stopped)
        {
            _sink?.TurnEnded("interrupted");
        }
        else
        {
            var stopReason = AsString(response?["stopReason"]);
            if (stopReason is not null && StopText(stopReason) is { } why)
            {
                _sink?.Part(new JsonObject
                {
                    ["kind"] = "system",
                    ["code"] = $"stop_{stopReason}",
                    ["text"] = $"{_options.Name} {why}",
                });
            }

            _sink?.TurnEnded("stop");
        }

        lock (_gate)
        {
            if (_queue.Count > 0 && !_closed && !_gone)
            {
                next = _queue.Dequeue();
            }
        }

        if (next is not null && _sink is not null)
        {
            if (next.Logged)
            {
                _sink.TurnStarted();
            }
            else
            {
                _sink.Delivered(next.Text, next.Source);
            }

            lock (_gate)
            {
                StartTurnLocked(next.Text);
            }
        }
    }

    private void OnUpdate(JsonObject paramsObj)
    {
        if (paramsObj["update"] is not JsonObject update)
        {
            return;
        }

        var kind = AsString(update["sessionUpdate"]);
        if (kind == "available_commands_update")
        {
            var updateSession = AsString(paramsObj["sessionId"]);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (update["availableCommands"] is JsonArray cmds)
            {
                foreach (var c in cmds.OfType<JsonObject>())
                {
                    if (AsString(c["name"]) is { Length: > 0 } name)
                    {
                        names.Add(name.TrimStart('/'));
                    }
                }
            }

            lock (_gate)
            {
                if (string.IsNullOrEmpty(_session) || updateSession == _session)
                {
                    _availableCommands = names;
                }
            }

            return;
        }

        lock (_gate)
        {
            if (!_live || AsString(paramsObj["sessionId"]) != _session)
            {
                return;
            }
        }

        if (kind == "usage_update")
        {
            var used = NumLong(update["used"]);
            var size = NumLong(update["size"]);
            double? amount = update["cost"] is JsonObject c && c["amount"] is JsonValue av && av.GetValueKind() == JsonValueKind.Number
                ? NumDouble(av)
                : null;
            var turnUsage = _options.ExtractUpdateUsage?.Invoke(update);
            RecordUsage(used, size, amount, turnUsage);
            return;
        }

        lock (_gate)
        {
            if (!_prompting)
            {
                return;
            }
        }

        switch (kind)
        {
            case "agent_message_chunk":
                AppendChunk("text", update["content"] as JsonObject, AsString(update["messageId"]) ?? string.Empty);
                break;
            case "agent_thought_chunk":
                AppendChunk("reasoning", update["content"] as JsonObject, AsString(update["messageId"]) ?? string.Empty);
                break;
            case "tool_call":
            case "tool_call_update":
                UpdateTool(update);
                break;
            case "plan":
                FlushBuffer();
                var entries = new JsonArray();
                foreach (var e in (update["entries"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var item = new JsonObject
                    {
                        ["content"] = AsString(e["content"]) ?? string.Empty,
                        ["status"] = AsString(e["status"]) ?? "pending",
                    };
                    if (AsString(e["priority"]) is { Length: > 0 } prio)
                    {
                        item["priority"] = prio;
                    }

                    entries.Add(item);
                }

                EmitPlan(entries);
                break;
        }
    }

    private void AppendChunk(string kind, JsonObject? content, string messageId)
    {
        var text = BlockText(content);
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        ChunkBuffer? toFlush = null;
        lock (_gate)
        {
            if (_buffer is not null && (_buffer.Kind != kind || _buffer.Message != messageId))
            {
                toFlush = _buffer;
                _buffer = null;
            }

            _buffer ??= new ChunkBuffer { Kind = kind, Message = messageId };
            _buffer.Text.Append(text);
        }

        if (toFlush is not null)
        {
            EmitBuffer(toFlush);
        }
    }

    private void FlushBuffer()
    {
        ChunkBuffer? part;
        lock (_gate)
        {
            part = _buffer;
            _buffer = null;
        }

        if (part is not null)
        {
            EmitBuffer(part);
        }
    }

    private void EmitBuffer(ChunkBuffer part)
    {
        var trimmed = part.Text.ToString().Trim();
        if (trimmed.Length == 0 || _sink is null)
        {
            return;
        }

        int turn, seq;
        lock (_gate)
        {
            turn = _turn;
            seq = ++_partCount;
        }

        _sink.Part(new JsonObject
        {
            ["kind"] = part.Kind,
            ["id"] = $"{_runId}:{turn}:{part.Kind}:{seq}",
            ["text"] = trimmed,
        });
    }

    private ToolState UpdateTool(JsonObject update)
    {
        FlushBuffer();
        var callId = AsString(update["toolCallId"]) ?? string.Empty;
        ToolState tool;
        lock (_gate)
        {
            if (!_tools.TryGetValue(callId, out tool!))
            {
                tool = new ToolState { Id = $"{_runId}:{_turn}:{callId}" };
                _tools[callId] = tool;
            }

            if (AsString(update["kind"]) is { Length: > 0 } k)
            {
                tool.Name = k;
            }

            if (AsString(update["title"]) is { Length: > 0 } t)
            {
                tool.Title = t;
            }

            if (AsString(update["status"]) is { Length: > 0 } s)
            {
                tool.Status = s;
            }

            if (update["rawInput"] is { } rawIn)
            {
                tool.Input = rawIn.DeepClone();
            }

            if (update["locations"] is JsonArray locs && locs.FirstOrDefault() is JsonObject firstLoc && AsString(firstLoc["path"]) is { Length: > 0 } p)
            {
                tool.Path = NormalizeWindowsDrivePath(p);
            }

            if (update["content"] is JsonArray contentArr)
            {
                var diffs = new List<JsonObject>();
                var outputs = new List<string>();
                foreach (var c in contentArr.OfType<JsonObject>())
                {
                    var cType = AsString(c["type"]);
                    if (cType == "diff")
                    {
                        diffs.Add(AcpDiff.LineDiff(NormalizeWindowsDrivePath(AsString(c["path"]) ?? string.Empty), AsString(c["oldText"]), AsString(c["newText"]) ?? string.Empty));
                    }
                    else if (cType == "content")
                    {
                        var text = BlockText(c["content"] as JsonObject);
                        if (!string.IsNullOrEmpty(text))
                        {
                            outputs.Add(text);
                        }
                    }
                }

                tool.Diff = diffs;
                tool.Output = string.Join('\n', outputs);
            }

            if (tool.Output.Length == 0 && update["rawOutput"] is { } rawOut)
            {
                tool.Output = RawText(rawOut);
            }
        }

        WriteTool(tool);
        return tool;
    }

    internal static string NormalizeWindowsDrivePath(string path) =>
        path.Length >= 4 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':' && (path[3] == '/' || path[3] == '\\')
            ? path[1..]
            : path;

    private void WriteTool(ToolState tool)
    {
        var status = tool.Status == "completed" ? "done" : tool.Status == "failed" ? "error" : "running";
        var input = tool.Input is JsonObject io && io.Count > 0 || string.IsNullOrEmpty(tool.Path)
            ? tool.Input.DeepClone()
            : new JsonObject { ["path"] = tool.Path };
        var part = new JsonObject
        {
            ["kind"] = "tool",
            ["id"] = tool.Id,
            ["name"] = tool.Name,
            ["title"] = !string.IsNullOrEmpty(tool.Title) ? tool.Title : tool.Name,
            ["input"] = input,
            ["status"] = status,
        };
        if (tool.Diff.Count > 0)
        {
            part["diff"] = new JsonArray([.. tool.Diff.Select(d => d.DeepClone())]);
        }

        var written = part.ToJsonString();
        if (status == "running" && written == tool.Written)
        {
            return;
        }

        tool.Written = written;
        part["output"] = tool.Output;
        _sink?.Part(part);
    }

    private void EmitPlan(JsonArray entries, string? text = null)
    {
        var obj = new JsonObject
        {
            ["kind"] = "plan",
            ["id"] = "plan",
            ["entries"] = entries.DeepClone(),
        };
        if (!string.IsNullOrEmpty(text))
        {
            obj["text"] = text;
        }

        _sink?.Part(obj);
    }

    private void RecordUsage(long used, long window, double? amount, AcpUsage? tokens)
    {
        bool costChanged = false;
        bool compacting;
        AcpUsage? toEmit;
        lock (_gate)
        {
            if (amount is double a && Math.Abs(a - _cost) > double.Epsilon)
            {
                if (a < _cost)
                {
                    _costBefore = 0;
                }

                _cost = a;
                costChanged = true;
            }

            var clamped = Math.Max(0, used);
            _turnContext = clamped;
            if (window > 0)
            {
                _turnWindow = window;
            }

            compacting = _compacting;
            if (compacting)
            {
                _compactAfter = clamped;
            }

            if (tokens is not null)
            {
                _turnUsage = tokens;
            }

            toEmit = _turnUsage;
        }

        if (costChanged)
        {
            _sink?.State(new JsonObject { ["cost"] = _cost });
        }

        if (!compacting)
        {
            EmitUsage(toEmit);
        }
    }

    private void EmitUsage(AcpUsage? tokens)
    {
        if (_sink is null)
        {
            return;
        }

        var norm = tokens is not null ? AcpUsageHelper.Normalize(tokens) : new NormalizedUsage(0, 0, 0, 0, 0);
        int turn;
        double deltaCost;
        long context, window;
        lock (_gate)
        {
            turn = _turn;
            deltaCost = Math.Max(0, _cost - _costBefore);
            context = _turnContext;
            window = _turnWindow;
        }

        var part = new JsonObject
        {
            ["kind"] = "usage",
            ["id"] = $"{_runId}:{turn}:usage",
            ["input"] = norm.Input,
            ["output"] = norm.Output,
            ["reasoning"] = norm.Reasoning,
            ["cache_read"] = norm.CacheRead,
            ["cache_write"] = norm.CacheWrite,
            ["cost"] = deltaCost,
            ["context"] = context,
        };
        if (window > 0)
        {
            part["window"] = window;
        }

        _sink.Part(part);
    }

    private async Task<JsonNode?> HandlePermissionAsync(JsonObject paramsObj, CancellationToken cancellationToken)
    {
        var toolCall = paramsObj["toolCall"] as JsonObject ?? new JsonObject();
        ToolState? tool;
        lock (_gate)
        {
            tool = _prompting ? UpdateTool(toolCall) : null;
        }

        var cancelled = new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };
        lock (_gate)
        {
            if (!_prompting || _cancelling || _closed || cancellationToken.IsCancellationRequested)
            {
                return cancelled;
            }
        }

        var options = (paramsObj["options"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (tool is not null && _options.AllowPermission is not null
            && _options.AllowPermission(new AcpToolInfo(tool.Name, tool.Title, tool.Input), _launch))
        {
            var allowOnce = options.FirstOrDefault(o => AsString(o["kind"]) == "allow_once");
            if (allowOnce is not null && AsString(allowOnce["optionId"]) is { Length: > 0 } optId)
            {
                return new JsonObject
                {
                    ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = optId },
                };
            }
        }

        var title = !string.IsNullOrEmpty(tool?.Title) ? tool!.Title : AsString(toolCall["title"]) ?? string.Empty;
        var what = !string.IsNullOrEmpty(title) ? title : tool?.Name ?? "a tool";
        var kindPrefix = tool is not null && tool.Name != "other" ? $"{tool.Name}: " : string.Empty;

        return await AskAsync(
            new JsonObject
            {
                ["kind"] = "permission",
                ["text"] = $"{kindPrefix}{what}",
                ["options"] = new JsonArray("once", "always", "reject"),
            },
            (reply, text) =>
            {
                if (!string.IsNullOrEmpty(text))
                {
                    var msg = new QueuedMessage { Text = text, Source = "answer", Logged = true };
                    lock (_gate)
                    {
                        _queue.Enqueue(msg);
                    }

                    if (_options.Steers)
                    {
                        _ = Task.Run(() => SteerQueuedAnswer(msg));
                    }
                }

                var choice = reply.Count > 0 ? reply[0] : "reject";
                var optionId = OptionFor(options, choice);
                return optionId is not null
                    ? new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId } }
                    : cancelled.DeepClone();
            },
            cancelled,
            cancellationToken).ConfigureAwait(false);
    }

    private void SteerQueuedAnswer(QueuedMessage msg)
    {
        lock (_gate)
        {
            if (!_prompting || _cancelling || _closed)
            {
                return;
            }

            var list = _queue.ToList();
            if (!list.Remove(msg))
            {
                return;
            }

            _queue.Clear();
            foreach (var item in list)
            {
                _queue.Enqueue(item);
            }

            FirePromptLocked(msg.Text, steering: true);
        }
    }

    private Task<JsonNode?> AskAsync(
        JsonObject ask,
        Func<IReadOnlyList<string>, string?, JsonNode?> answer,
        JsonNode? cancelled,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_prompting || _cancelling || _closed || cancellationToken.IsCancellationRequested)
            {
                return Task.FromResult(cancelled?.DeepClone());
            }
        }

        FlushBuffer();
        PendingAsk pending;
        lock (_gate)
        {
            var id = $"ask-{_runId}-{_turn}-{++_askCount}";
            var copy = (JsonObject)ask.DeepClone();
            copy["id"] = id;
            pending = new PendingAsk
            {
                Id = id,
                Kind = AsString(copy["kind"]) ?? "permission",
                Ask = copy,
                Answer = answer,
                Cancelled = cancelled,
                Tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously),
            };
            _asks.Enqueue(pending);
        }

        if (cancellationToken.CanBeCanceled)
        {
            cancellationToken.Register(() => WithdrawAsk(pending));
        }

        RaiseNextAsk();
        return pending.Tcs.Task;
    }

    private void RaiseNextAsk()
    {
        PendingAsk? next;
        lock (_gate)
        {
            if (_raised is not null || _sink is null || _asks.Count == 0)
            {
                return;
            }

            next = _asks.Dequeue();
            _raised = next;
        }

        _sink?.Asked(next.Ask);
    }

    private void WithdrawAsk(PendingAsk pending)
    {
        bool wasRaised = false;
        bool found = false;
        lock (_gate)
        {
            if (ReferenceEquals(_raised, pending))
            {
                _raised = null;
                wasRaised = true;
                found = true;
            }
            else
            {
                var list = _asks.ToList();
                if (list.Remove(pending))
                {
                    _asks.Clear();
                    foreach (var item in list)
                    {
                        _asks.Enqueue(item);
                    }

                    found = true;
                }
            }
        }

        if (!found)
        {
            return;
        }

        pending.Tcs.TrySetResult(pending.Cancelled?.DeepClone());
        if (wasRaised)
        {
            _sink?.Answered(pending.Id, "cancel");
            RaiseNextAsk();
        }
    }

    private void CancelAsks()
    {
        PendingAsk? raised;
        List<PendingAsk> queued;
        lock (_gate)
        {
            raised = _raised;
            _raised = null;
            queued = [.. _asks];
            _asks.Clear();
        }

        if (raised is not null)
        {
            raised.Tcs.TrySetResult(raised.Cancelled?.DeepClone());
            _sink?.Answered(raised.Id, "cancel");
        }

        foreach (var pending in queued)
        {
            pending.Tcs.TrySetResult(pending.Cancelled?.DeepClone());
        }
    }

    private async Task SetUpAsync(string sessionId, JsonObject opened, CancellationToken cancellationToken)
    {
        var settings = _options.GetSettings?.Invoke(_launch);
        if (settings is null)
        {
            return;
        }

        if (!string.IsNullOrEmpty(settings.Mode))
        {
            var modesObj = opened["modes"] as JsonObject;
            var offered = (modesObj?["availableModes"] as JsonArray)?.OfType<JsonObject>()
                .Select(m => AsString(m["id"])).OfType<string>().ToList();
            var targetMode = settings.Mode;
            if (offered is not null && !offered.Contains(targetMode, StringComparer.Ordinal))
            {
                string? fallback = null;
                if (settings.ModeFallbacks is not null && settings.ModeFallbacks.TryGetValue(targetMode, out var fallbacks))
                {
                    fallback = fallbacks.FirstOrDefault(m => offered.Contains(m, StringComparer.Ordinal));
                }

                if (fallback is null)
                {
                    throw new InvalidOperationException($"{_options.Name} has no mode \"{targetMode}\" (offered: {string.Join(", ", offered)})");
                }

                targetMode = fallback;
            }

            if (AsString(modesObj?["currentModeId"]) != targetMode)
            {
                await CallAsync("session/set_mode", new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["modeId"] = targetMode,
                }, SessionTimeout, cancellationToken).ConfigureAwait(false);
            }
        }

        var configOptions = (opened["configOptions"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var desiredModel = settings.Model;
        var desiredEffort = settings.Effort;
        var explicitEffort = !string.IsNullOrEmpty(desiredEffort);

        foreach (var id in new[] { "model", "thought_level" })
        {
            var wanted = id == "model" ? desiredModel : desiredEffort;
            if (string.IsNullOrEmpty(wanted))
            {
                continue;
            }

            var inferredEffort = id == "thought_level" && !explicitEffort;
            var option = configOptions.FirstOrDefault(o => AsString(o["id"]) == id)
                ?? configOptions.FirstOrDefault(o => AsString(o["category"]) == id);
            var what = id == "model" ? "model" : "effort";
            if (option is null || AsString(option["type"]) != "select")
            {
                if (inferredEffort)
                {
                    continue;
                }

                throw new InvalidOperationException($"{_options.Name} offers no choice of the {what}, but the session asks for \"{wanted}\"");
            }

            var offered = ExtractSelectOptions(option);
            JsonObject? FindChoice(string target)
            {
                var wants = new List<string> { target };
                if (settings.EffortAliases is not null && settings.EffortAliases.TryGetValue(target, out var aliases))
                {
                    wants.AddRange(aliases);
                }

                bool Same(string? s) => s is not null && wants.Any(w => string.Equals(w, s, StringComparison.OrdinalIgnoreCase));
                return offered.FirstOrDefault(o => Same(AsString(o["value"])))
                    ?? offered.FirstOrDefault(o => Same(AsString(o["name"])));
            }

            var choice = FindChoice(wanted);
            if (choice is null && id == "model" && settings.SplitEffortSuffix)
            {
                var match = EffortSuffixRegex().Match(wanted);
                if (match.Success)
                {
                    choice = FindChoice(match.Groups[1].Value);
                    if (choice is not null && string.IsNullOrEmpty(desiredEffort))
                    {
                        desiredEffort = match.Groups[2].Value.ToLowerInvariant();
                    }
                }
            }

            if (choice is null)
            {
                if (inferredEffort)
                {
                    continue;
                }

                var vals = string.Join(", ", offered.Select(o => AsString(o["value"])).OfType<string>());
                throw new InvalidOperationException($"{_options.Name} does not offer the {what} \"{wanted}\" (offered: {vals})");
            }

            var value = AsString(choice["value"]) ?? string.Empty;
            if (value != AsString(option["currentValue"]))
            {
                var set = await CallAsync("session/set_config_option", new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["configId"] = AsString(option["id"]),
                    ["value"] = value,
                }, SessionTimeout, cancellationToken).ConfigureAwait(false);
                if (set["configOptions"] is JsonArray updatedOpts)
                {
                    configOptions = [.. updatedOpts.OfType<JsonObject>()];
                }
            }
        }
    }

    private async Task<JsonObject> LoggedInAsync(
        IReadOnlyList<JsonObject> methods,
        string method,
        Func<JsonObject> buildParams,
        CancellationToken cancellationToken)
    {
        try
        {
            return await CallAsync(method, buildParams(), SessionTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (RpcErrorException e) when (e.Code == AuthRequired)
        {
        }

        var nonTerminal = methods.Where(m => AsString(m["type"]) != "terminal").ToList();
        var methodId = _options.AuthMethod?.Invoke(nonTerminal);
        try
        {
            if (string.IsNullOrEmpty(methodId))
            {
                throw new InvalidOperationException("no stored login");
            }

            await CallAsync("authenticate", new JsonObject { ["methodId"] = methodId }, AuthenticateTimeout, cancellationToken).ConfigureAwait(false);
            return await CallAsync(method, buildParams(), SessionTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"{_options.Name} is not logged in: {_options.LoginHint} ({e.Message})", e);
        }
    }

    private async Task<JsonObject> CallAsync(string method, JsonObject paramsObj, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            return await SendRequestRawAsync(method, paramsObj, cts.Token).ConfigureAwait(false);
        }
        catch (RpcErrorException e)
        {
            throw new RpcErrorException(e.Code, $"{_options.Name}: {method}: {Explained(e)}", e);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{_options.Name}: {method}: no answer in {(int)Math.Round(timeout.TotalSeconds)} s");
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"{_options.Name}: {method}: {Explained(e)}", e);
        }
    }

    private async Task<JsonObject> SendRequestRawAsync(string method, JsonObject paramsObj, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextRpcId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpc[id] = tcs;

        using var reg = cancellationToken.Register(() =>
        {
            if (_pendingRpc.TryRemove(id, out var pending))
            {
                pending.TrySetCanceled(cancellationToken);
            }
        });

        WriteRpc(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = paramsObj,
        });

        var reply = await tcs.Task.ConfigureAwait(false);
        if (reply["error"] is JsonObject err)
        {
            var code = (int)NumLong(err["code"]);
            var msg = AsString(err["message"]) ?? "RPC error";
            throw new RpcErrorException(code, msg, err["data"]);
        }

        return reply["result"] as JsonObject ?? new JsonObject();
    }

    private void SendNotification(string method, JsonObject paramsObj) =>
        WriteRpc(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = paramsObj,
        });

    private void WriteRpc(JsonObject obj)
    {
        var line = obj.ToJsonString();
        lock (_writeGate)
        {
            if (_stdin is null)
            {
                return;
            }

            try
            {
                _stdin.Write(line);
                _stdin.Write('\n');
                _stdin.Flush();
            }
            catch (Exception)
            {
            }
        }
    }

    private string? PrefaceOf() => AsString(_launch?["preface"]) ?? AsString(_config?["preface"]);

    private string Explained(Exception e)
    {
        var text = e.Message;
        var advice = _options.Advice?.Invoke(text);
        return !string.IsNullOrEmpty(advice) ? $"{text}: {advice}" : text;
    }

    private static string? OptionFor(IReadOnlyList<JsonObject> options, string reply)
    {
        string[] kinds = reply == "once"
            ? ["allow_once", "allow_always"]
            : reply == "always"
                ? ["allow_always", "allow_once"]
                : ["reject_once", "reject_always"];
        foreach (var kind in kinds)
        {
            var match = options.FirstOrDefault(o => AsString(o["kind"]) == kind);
            if (match is not null && AsString(match["optionId"]) is { Length: > 0 } id)
            {
                return id;
            }
        }

        return null;
    }

    private static List<JsonObject> ExtractSelectOptions(JsonObject option)
    {
        var list = new List<JsonObject>();
        foreach (var item in (option["options"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (item["options"] is JsonArray group)
            {
                list.AddRange(group.OfType<JsonObject>());
            }
            else
            {
                list.Add(item);
            }
        }

        return list;
    }

    private static List<string> ExtractReplyList(JsonNode? reply)
    {
        if (reply is JsonArray arr)
        {
            return [.. arr.Select(AcpElicitation.Str)];
        }

        var single = AcpElicitation.Str(reply);
        return single.Length > 0 ? [single] : [];
    }

    private static List<string>? ReadArgv(JsonNode? node)
    {
        if (node is not JsonArray arr)
        {
            return null;
        }

        return [.. arr.Select(AsString).Where(s => s is { Length: > 0 }).OfType<string>()];
    }

    private static string BlockText(JsonObject? block)
    {
        if (block is null)
        {
            return string.Empty;
        }

        return AsString(block["type"]) switch
        {
            "text" => AsString(block["text"]) ?? string.Empty,
            "resource_link" => AsString(block["uri"]) ?? string.Empty,
            "resource" => AsString((block["resource"] as JsonObject)?["text"]) ?? string.Empty,
            _ => string.Empty,
        };
    }

    private static string RawText(JsonNode raw)
    {
        if (raw is JsonValue v && v.GetValueKind() == JsonValueKind.String)
        {
            return v.GetValue<string>();
        }

        if (raw is JsonObject o)
        {
            foreach (var key in new[] { "output", "stdout", "content", "text", "error" })
            {
                if (AsString(o[key]) is { Length: > 0 } s)
                {
                    return s;
                }
            }
        }

        return raw.ToJsonString();
    }

    private static string? StopText(string reason) => reason switch
    {
        "refusal" => "refused to continue",
        "max_tokens" => "stopped: the answer reached the token limit",
        "max_turn_requests" => "stopped: the turn reached the limit of model requests",
        _ => null,
    };

    private static string? AsString(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static long NumLong(JsonNode? node)
    {
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.Number)
        {
            if (v.TryGetValue(out long l))
            {
                return l;
            }

            if (v.TryGetValue(out double d) && double.IsFinite(d))
            {
                return (long)d;
            }
        }

        return 0;
    }

    private static double NumDouble(JsonNode? node)
    {
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out double d) && double.IsFinite(d))
        {
            return d;
        }

        return 0;
    }

    private static bool TryGetLong(JsonNode? node, out long value)
    {
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    [GeneratedRegex(@"^(.+)-(low|medium|high|xhigh|max)$", RegexOptions.IgnoreCase)]
    private static partial Regex EffortSuffixRegex();
}
