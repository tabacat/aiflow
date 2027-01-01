using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;

namespace CliPi;

public sealed class PiSessionAdapter : ISessionAdapter
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pendingRpc = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _pendingUiMethods = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ToolExecutionState> _toolStates = new(StringComparer.Ordinal);
    private readonly Lock _turnLock = new();
    private readonly Lock _stderrLock = new();
    private readonly StringBuilder _stderrTail = new();
    private readonly StringBuilder _textBuffer = new();
    private readonly StringBuilder _thinkingBuffer = new();

    private Process? _process;
    private IAdapterSink? _sink;
    private CancellationTokenSource? _readerCts;
    private Task? _stdoutTask;
    private Task? _stderrTask;
    private int _rpcSeq;
    private int _partSeq;
    private string _threadId = "";
    private string? _sessionFile;
    private bool _turnActive;
    private bool _turnStartedEmitted;
    private bool _turnEndedEmitted;
    private bool _turnAborted;
    private string? _turnError;
    private string? _currentTurnRef;
    private string? _activeTextPartId;
    private string? _activeThinkingPartId;
    private CancellationTokenSource? _agentEndFallbackCts;
    private volatile bool _closing;

    internal TimeSpan AgentEndGracePeriod { get; set; } = TimeSpan.FromMilliseconds(250);

    public PiSessionAdapter()
    {
    }

    public async Task<AdapterOpened> OpenAsync(
        AdapterOpenRequest request,
        IAdapterSink sink,
        CancellationToken cancellationToken)
    {
        _sink = sink;
        var config = request.Config ?? new JsonObject();
        var exe = config["exe"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(exe))
        {
            throw new InvalidOperationException("PiSessionAdapter requires 'exe' in adapter config.");
        }

        var args = BuildPiArgs(request, config);
        var psi = PiProcess.BuildStartInfo(exe, args, request.Cwd, request.Env);
        _process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start Pi RPC process '{exe}'.");

        _readerCts = new CancellationTokenSource();
        _stdoutTask = Task.Run(() => ReadStdoutLoopAsync(_process.StandardOutput.BaseStream, _readerCts.Token));
        _stderrTask = Task.Run(() => ReadStderrLoopAsync(_process.StandardError, _readerCts.Token));

        var stateData = await SendRpcAsync("get_state", null, cancellationToken).ConfigureAwait(false);
        ApplyState(stateData, request.ThreadId);

        return new AdapterOpened
        {
            ThreadId = _threadId,
            MidTurn = "reported",
            SupportsCompact = true,
            SupportsRewind = true,
            SupportsContextUsage = true,
        };
    }

    public async Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken)
    {
        bool busy;
        lock (_turnLock)
        {
            busy = request.Busy || _turnActive;
        }

        if (busy)
        {
            await SendRpcAsync(
                "steer",
                new JsonObject { ["message"] = request.Text },
                cancellationToken).ConfigureAwait(false);
            return "sent";
        }

        lock (_turnLock)
        {
            CancelAgentEndFallbackLocked();
            _turnActive = true;
            _turnStartedEmitted = false;
            _turnEndedEmitted = false;
            _turnAborted = false;
            _turnError = null;
            _currentTurnRef = null;
            _activeTextPartId = null;
            _activeThinkingPartId = null;
            _textBuffer.Clear();
            _thinkingBuffer.Clear();
            _toolStates.Clear();
        }

        try
        {
            await SendRpcAsync(
                "prompt",
                new JsonObject { ["message"] = request.Text },
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_turnLock)
            {
                _turnActive = false;
                _turnStartedEmitted = false;
                _turnEndedEmitted = false;
            }
            throw;
        }

        return "sent";
    }

    public async Task InterruptAsync(CancellationToken cancellationToken)
    {
        if (_closing || _process is null || _process.HasExited)
        {
            return;
        }

        try
        {
            await SendRpcAsync("abort", null, cancellationToken).ConfigureAwait(false);
        }
        catch when (_closing)
        {
            // Ignore abort failures during shutdown.
        }
    }

    public async Task ReplyAsync(AdapterReplyRequest request, CancellationToken cancellationToken)
    {
        _pendingUiMethods.TryRemove(request.AskId, out var method);
        method ??= string.Equals(request.AskKind, "permission", StringComparison.OrdinalIgnoreCase)
            ? "confirm"
            : "input";

        var replyString = ExtractReplyString(request.Reply, request.Text);
        var response = new JsonObject
        {
            ["type"] = "extension_ui_response",
            ["id"] = request.AskId,
        };

        if (string.Equals(method, "confirm", StringComparison.OrdinalIgnoreCase))
        {
            var confirmed = replyString.Equals("once", StringComparison.OrdinalIgnoreCase)
                || replyString.Equals("always", StringComparison.OrdinalIgnoreCase)
                || replyString.Equals("allow", StringComparison.OrdinalIgnoreCase)
                || replyString.Equals("yes", StringComparison.OrdinalIgnoreCase)
                || replyString.Equals("true", StringComparison.OrdinalIgnoreCase)
                || replyString.Equals("ok", StringComparison.OrdinalIgnoreCase);
            response["confirmed"] = confirmed;
        }
        else
        {
            response["value"] = request.Text ?? replyString;
        }

        await WriteJsonLineAsync(response, cancellationToken).ConfigureAwait(false);
        _sink?.Answered(request.AskId, request.Text ?? replyString);
    }

    public async Task<AdapterCompacted?> CompactAsync(CancellationToken cancellationToken)
    {
        var data = await SendRpcAsync("compact", null, cancellationToken).ConfigureAwait(false);
        int? after = null;
        if (TryGetInt(data, "estimatedTokensAfter", out var est))
        {
            after = est;
        }
        else if (TryGetInt(data, "tokensAfter", out var exact))
        {
            after = exact;
        }

        return new AdapterCompacted { After = after };
    }

    public async Task<AdapterRewound?> RewindAsync(AdapterRewindRequest request, CancellationToken cancellationToken)
    {
        var fallbackThread = string.IsNullOrWhiteSpace(_threadId) ? request.ThreadId : _threadId;
        if (string.IsNullOrWhiteSpace(request.Ref))
        {
            return new AdapterRewound { ThreadId = fallbackThread, Rewound = false };
        }

        var forkEntries = await FetchForkMessagesAsync(cancellationToken).ConfigureAwait(false);
        if (!forkEntries.Contains(request.Ref, StringComparer.Ordinal))
        {
            return new AdapterRewound { ThreadId = fallbackThread, Rewound = false };
        }

        await SendRpcAsync(
            "fork",
            new JsonObject { ["entryId"] = request.Ref },
            cancellationToken).ConfigureAwait(false);

        var stateData = await SendRpcAsync("get_state", null, cancellationToken).ConfigureAwait(false);
        ApplyState(stateData, fallbackThread);

        return new AdapterRewound
        {
            ThreadId = _threadId,
            Rewound = true,
        };
    }

    public async Task<JsonObject?> ContextUsageAsync(CancellationToken cancellationToken)
    {
        var data = await SendRpcAsync("get_session_stats", null, cancellationToken).ConfigureAwait(false);
        if (data is null)
        {
            return null;
        }

        var contextUsage = data["contextUsage"] as JsonObject;
        var tokens = data["tokens"] as JsonObject;

        var used = GetLong(contextUsage, "tokens");
        if (used <= 0 && tokens is not null)
        {
            used = GetLong(tokens, "total");
            if (used <= 0)
            {
                used = GetLong(tokens, "input") + GetLong(tokens, "cacheRead") + GetLong(tokens, "cacheWrite");
            }
        }

        var window = GetLong(contextUsage, "contextWindow");
        if (window < 1)
        {
            window = 200_000;
        }

        return new JsonObject
        {
            ["kind"] = "context",
            ["id"] = "context",
            ["used"] = used,
            ["window"] = window,
            ["categories"] = new JsonArray
            {
                new JsonObject
                {
                    ["key"] = "messages",
                    ["tokens"] = used,
                },
            },
        };
    }

    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        lock (_turnLock)
        {
            CancelAgentEndFallbackLocked();
        }

        var process = _process;
        if (process is not null)
        {
            try
            {
                process.StandardInput.Close();
            }
            catch
            {
                // Ignore if already closed.
            }

            try
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                waitCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
                if (!process.HasExited)
                {
                    await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // Kill below if graceful exit timed out.
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort kill.
            }
        }

        if (_readerCts is not null)
        {
            try
            {
                await _readerCts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore cancellation error.
            }
        }

        FailAllPendingRpc(new OperationCanceledException("Pi session adapter closed."));

        await AwaitTaskSafelyAsync(_stdoutTask).ConfigureAwait(false);
        await AwaitTaskSafelyAsync(_stderrTask).ConfigureAwait(false);

        process?.Dispose();
        _process = null;
        _readerCts?.Dispose();
        _readerCts = null;
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync(CancellationToken.None).ConfigureAwait(false);
        _writeLock.Dispose();
    }

    private static List<string> BuildPiArgs(AdapterOpenRequest request, JsonObject config)
    {
        var args = new List<string>();
        if (config["extra_args"] is JsonArray extraArgs)
        {
            foreach (var item in extraArgs)
            {
                var s = item?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    args.Add(s);
                }
            }
        }

        args.Add("--mode");
        args.Add("rpc");

        var sessionDir = config["session_dir"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(sessionDir))
        {
            Directory.CreateDirectory(sessionDir);
            args.Add("--session-dir");
            args.Add(sessionDir);
        }

        var resumeTarget = request.AdapterState?["session_file"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(resumeTarget))
        {
            resumeTarget = request.ThreadId;
        }
        if (!string.IsNullOrWhiteSpace(resumeTarget))
        {
            args.Add("--session");
            args.Add(resumeTarget);
        }

        var model = config["model"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add("--model");
            args.Add(model);
        }

        var effort = config["effort"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(effort))
        {
            args.Add("--thinking");
            args.Add(effort);
        }

        var isReview = config["is_review"]?.GetValueKind() == JsonValueKind.True;
        var access = config["access"]?.GetValue<string>();
        var readOnly = isReview || string.Equals(access, "read", StringComparison.OrdinalIgnoreCase);

        if (readOnly)
        {
            args.Add("--tools");
            args.Add("read,grep,find,ls");
            args.Add("--no-extensions");
            args.Add("--no-skills");
            args.Add("--no-prompt-templates");
            args.Add("--no-themes");
            args.Add("--no-approve");
        }
        else
        {
            var hookExtPath = config["hook_extension_path"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(hookExtPath) && File.Exists(hookExtPath))
            {
                args.Add("-e");
                args.Add(hookExtPath);
            }
        }

        var promptFile = config["system_prompt_file"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(promptFile) || !File.Exists(promptFile))
        {
            var systemPrompt = config["system_prompt"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(systemPrompt))
            {
                var targetDir = config["prompt_dir"]?.GetValue<string>()
                    ?? sessionDir
                    ?? Path.GetTempPath();
                Directory.CreateDirectory(targetDir);
                promptFile = Path.Combine(targetDir, "pi-system-prompt.md");
                File.WriteAllText(promptFile, systemPrompt, new UTF8Encoding(false));
            }
        }
        if (!string.IsNullOrWhiteSpace(promptFile) && File.Exists(promptFile))
        {
            args.Add("--append-system-prompt");
            args.Add(promptFile);
        }

        return args;
    }

    private void ApplyState(JsonObject? stateData, string? fallbackThreadId)
    {
        var sessionId = stateData?["sessionId"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _threadId = sessionId;
        }
        else if (string.IsNullOrWhiteSpace(_threadId))
        {
            _threadId = !string.IsNullOrWhiteSpace(fallbackThreadId)
                ? fallbackThreadId
                : Guid.NewGuid().ToString("N");
        }

        var sessionFile = stateData?["sessionFile"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(sessionFile))
        {
            _sessionFile = sessionFile;
            _sink?.State(new JsonObject { ["session_file"] = _sessionFile });
        }
    }

    private async Task<JsonObject?> SendRpcAsync(
        string commandType,
        JsonObject? fields,
        CancellationToken cancellationToken)
    {
        var id = $"rpc-{Interlocked.Increment(ref _rpcSeq)}";
        var payload = new JsonObject
        {
            ["id"] = id,
            ["type"] = commandType,
        };
        if (fields is not null)
        {
            foreach (var (k, v) in fields)
            {
                payload[k] = v?.DeepClone();
            }
        }

        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpc[id] = tcs;

        using var reg = cancellationToken.Register(() =>
        {
            if (_pendingRpc.TryRemove(id, out var pending))
            {
                pending.TrySetCanceled(cancellationToken);
            }
        });

        try
        {
            await WriteJsonLineAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _pendingRpc.TryRemove(id, out _);
            throw;
        }

        var response = await tcs.Task.ConfigureAwait(false);
        if (response["success"]?.GetValueKind() == JsonValueKind.False)
        {
            var err = response["error"]?.GetValue<string>() ?? $"Pi RPC command '{commandType}' failed.";
            throw new InvalidOperationException(err);
        }

        return response["data"] as JsonObject;
    }

    private async Task WriteJsonLineAsync(JsonObject obj, CancellationToken cancellationToken)
    {
        var process = _process ?? throw new InvalidOperationException("Pi RPC process is not running.");
        var line = obj.ToJsonString() + "\n";
        var bytes = Encoding.UTF8.GetBytes(line);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadStdoutLoopAsync(Stream stdout, CancellationToken cancellationToken)
    {
        // Strict '\n' byte framing so Unicode U+2028/U+2029 never split JSON lines.
        var buffer = new byte[4096];
        using var lineBytes = new MemoryStream();

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await stdout.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                for (var i = 0; i < read; i++)
                {
                    var b = buffer[i];
                    if (b == (byte)'\n')
                    {
                        ProcessLineBytes(lineBytes);
                        lineBytes.SetLength(0);
                    }
                    else
                    {
                        lineBytes.WriteByte(b);
                    }
                }
            }

            if (lineBytes.Length > 0)
            {
                ProcessLineBytes(lineBytes);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            FailAllPendingRpc(ex);
        }
        finally
        {
            HandleProcessEof();
        }
    }

    private void ProcessLineBytes(MemoryStream lineBytes)
    {
        if (lineBytes.Length == 0)
        {
            return;
        }

        var raw = lineBytes.GetBuffer();
        var len = (int)lineBytes.Length;
        if (len > 0 && raw[len - 1] == (byte)'\r')
        {
            len--;
        }

        if (len == 0)
        {
            return;
        }

        var line = Encoding.UTF8.GetString(raw, 0, len);
        JsonObject? msg;
        try
        {
            msg = JsonNode.Parse(line) as JsonObject;
        }
        catch
        {
            return;
        }

        if (msg is null)
        {
            return;
        }

        HandleRpcMessage(msg);
    }

    private void HandleRpcMessage(JsonObject msg)
    {
        var type = msg["type"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(type))
        {
            return;
        }

        switch (type)
        {
            case "response":
                var id = msg["id"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(id) && _pendingRpc.TryRemove(id, out var tcs))
                {
                    tcs.TrySetResult(msg);
                }
                break;

            case "agent_start":
                EnsureTurnStarted();
                break;

            case "turn_start":
                EnsureTurnStarted();
                _ = RefreshCurrentTurnRefAsync();
                break;

            case "message_update":
                HandleMessageUpdate(msg);
                break;

            case "tool_execution_start":
                HandleToolStart(msg);
                break;

            case "tool_execution_update":
                HandleToolUpdate(msg);
                break;

            case "tool_execution_end":
                HandleToolEnd(msg);
                break;

            case "message_end":
                HandleMessageEnd(msg);
                break;

            case "compaction_start":
                _sink?.Part(new JsonObject
                {
                    ["kind"] = "system",
                    ["code"] = "compacting",
                    ["text"] = "Compacting session context...",
                });
                break;

            case "compaction_end":
                _sink?.Part(new JsonObject
                {
                    ["kind"] = "system",
                    ["code"] = "compacted",
                    ["text"] = "Session context compacted.",
                });
                break;

            case "extension_ui_request":
                HandleExtensionUiRequest(msg);
                break;

            case "agent_end":
                ScheduleAgentEndFallback();
                break;

            case "agent_settled":
                _ = FinalizeTurnAsync();
                break;
        }
    }

    private void EnsureTurnStarted()
    {
        bool emit;
        lock (_turnLock)
        {
            if (_turnStartedEmitted)
            {
                return;
            }
            _turnStartedEmitted = true;
            _turnActive = true;
            _turnEndedEmitted = false;
            emit = true;
        }

        if (emit)
        {
            _sink?.TurnStarted();
        }
    }

    private void HandleMessageUpdate(JsonObject msg)
    {
        if (msg["assistantMessageEvent"] is not JsonObject ev)
        {
            return;
        }

        var evType = ev["type"]?.GetValue<string>();
        switch (evType)
        {
            case "text_start":
                lock (_turnLock)
                {
                    _activeTextPartId = $"text-{Interlocked.Increment(ref _partSeq)}";
                    _textBuffer.Clear();
                }
                break;

            case "text_delta":
                {
                    var delta = ev["delta"]?.GetValue<string>() ?? "";
                    string partId;
                    string text;
                    lock (_turnLock)
                    {
                        _activeTextPartId ??= $"text-{Interlocked.Increment(ref _partSeq)}";
                        _textBuffer.Append(delta);
                        partId = _activeTextPartId;
                        text = _textBuffer.ToString();
                    }
                    _sink?.Part(new JsonObject
                    {
                        ["kind"] = "text",
                        ["id"] = partId,
                        ["text"] = text,
                    });
                    break;
                }

            case "text_end":
                {
                    var content = ev["content"]?.GetValue<string>();
                    string? partId;
                    string text;
                    lock (_turnLock)
                    {
                        partId = _activeTextPartId;
                        text = !string.IsNullOrWhiteSpace(content) ? content : _textBuffer.ToString();
                        _activeTextPartId = null;
                        _textBuffer.Clear();
                    }
                    if (!string.IsNullOrEmpty(text))
                    {
                        _sink?.Part(new JsonObject
                        {
                            ["kind"] = "text",
                            ["id"] = partId ?? $"text-{Interlocked.Increment(ref _partSeq)}",
                            ["text"] = text,
                        });
                    }
                    break;
                }

            case "thinking_start":
                lock (_turnLock)
                {
                    _activeThinkingPartId = $"reasoning-{Interlocked.Increment(ref _partSeq)}";
                    _thinkingBuffer.Clear();
                }
                break;

            case "thinking_delta":
                {
                    var delta = ev["delta"]?.GetValue<string>() ?? "";
                    string partId;
                    string text;
                    lock (_turnLock)
                    {
                        _activeThinkingPartId ??= $"reasoning-{Interlocked.Increment(ref _partSeq)}";
                        _thinkingBuffer.Append(delta);
                        partId = _activeThinkingPartId;
                        text = _thinkingBuffer.ToString();
                    }
                    _sink?.Part(new JsonObject
                    {
                        ["kind"] = "reasoning",
                        ["id"] = partId,
                        ["text"] = text,
                    });
                    break;
                }

            case "thinking_end":
                {
                    var content = ev["content"]?.GetValue<string>();
                    string? partId;
                    string text;
                    lock (_turnLock)
                    {
                        partId = _activeThinkingPartId;
                        text = !string.IsNullOrWhiteSpace(content) ? content : _thinkingBuffer.ToString();
                        _activeThinkingPartId = null;
                        _thinkingBuffer.Clear();
                    }
                    if (!string.IsNullOrEmpty(text))
                    {
                        _sink?.Part(new JsonObject
                        {
                            ["kind"] = "reasoning",
                            ["id"] = partId ?? $"reasoning-{Interlocked.Increment(ref _partSeq)}",
                            ["text"] = text,
                        });
                    }
                    break;
                }
        }
    }

    private void HandleToolStart(JsonObject msg)
    {
        var toolCallId = msg["toolCallId"]?.GetValue<string>() ?? $"tool-{Interlocked.Increment(ref _partSeq)}";
        var toolName = msg["toolName"]?.GetValue<string>() ?? "tool";
        var input = msg["args"]?.DeepClone() ?? new JsonObject();

        _toolStates[toolCallId] = new ToolExecutionState(toolName, input);

        _sink?.Part(new JsonObject
        {
            ["kind"] = "tool",
            ["id"] = toolCallId,
            ["name"] = toolName,
            ["title"] = toolName,
            ["input"] = input.DeepClone(),
            ["status"] = "running",
            ["output"] = "",
        });
    }

    private void HandleToolUpdate(JsonObject msg)
    {
        var toolCallId = msg["toolCallId"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            return;
        }

        _toolStates.TryGetValue(toolCallId, out var state);
        var toolName = msg["toolName"]?.GetValue<string>() ?? state?.Name ?? "tool";
        var input = state?.Input.DeepClone() ?? new JsonObject();
        var output = ExtractToolResultText(msg["partialResult"]);

        _sink?.Part(new JsonObject
        {
            ["kind"] = "tool",
            ["id"] = toolCallId,
            ["name"] = toolName,
            ["title"] = toolName,
            ["input"] = input,
            ["status"] = "running",
            ["output"] = output,
        });
    }

    private void HandleToolEnd(JsonObject msg)
    {
        var toolCallId = msg["toolCallId"]?.GetValue<string>() ?? $"tool-{Interlocked.Increment(ref _partSeq)}";
        _toolStates.TryRemove(toolCallId, out var state);
        var toolName = msg["toolName"]?.GetValue<string>() ?? state?.Name ?? "tool";
        var input = state?.Input.DeepClone() ?? new JsonObject();
        var isError = msg["isError"]?.GetValueKind() == JsonValueKind.True;
        var output = ExtractToolResultText(msg["result"]);

        _sink?.Part(new JsonObject
        {
            ["kind"] = "tool",
            ["id"] = toolCallId,
            ["name"] = toolName,
            ["title"] = toolName,
            ["input"] = input,
            ["status"] = isError ? "error" : "done",
            ["output"] = output,
        });
    }

    private void HandleMessageEnd(JsonObject msg)
    {
        if (msg["message"] is not JsonObject message)
        {
            return;
        }

        // Only assistant messages carry stopReason and canonical token usage.
        var role = message["role"]?.GetValue<string>();
        if (!string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var stopReason = message["stopReason"]?.GetValue<string>();
        lock (_turnLock)
        {
            if (string.Equals(stopReason, "aborted", StringComparison.OrdinalIgnoreCase))
            {
                _turnAborted = true;
            }
            else if (string.Equals(stopReason, "error", StringComparison.OrdinalIgnoreCase))
            {
                _turnError = message["errorMessage"]?.GetValue<string>() ?? "Pi turn failed.";
            }
        }

        if (message["usage"] is JsonObject usage)
        {
            var piInput = GetLong(usage, "input");
            var cacheRead = GetLong(usage, "cacheRead");
            var cacheWrite = GetLong(usage, "cacheWrite");
            var output = GetLong(usage, "output");
            var reasoning = GetLong(usage, "reasoning");
            var cost = GetDouble(usage["cost"] as JsonObject, "total");

            var canonicalInput = piInput + cacheRead;
            var contextUsage = msg["contextUsage"] as JsonObject ?? message["contextUsage"] as JsonObject;
            var contextTokens = GetLong(contextUsage, "tokens");
            if (contextTokens <= 0)
            {
                contextTokens = canonicalInput + cacheWrite;
            }

            _sink?.Part(new JsonObject
            {
                ["kind"] = "usage",
                ["input"] = canonicalInput,
                ["output"] = output,
                ["reasoning"] = reasoning,
                ["cache_read"] = cacheRead,
                ["cache_write"] = cacheWrite,
                ["cost"] = cost,
                ["context"] = contextTokens,
            });
        }
    }

    private void HandleExtensionUiRequest(JsonObject msg)
    {
        var id = msg["id"]?.GetValue<string>() ?? $"ui-{Interlocked.Increment(ref _partSeq)}";
        var method = msg["method"]?.GetValue<string>() ?? "";
        var title = msg["title"]?.GetValue<string>() ?? "";
        var message = msg["message"]?.GetValue<string>() ?? msg["placeholder"]?.GetValue<string>() ?? "";
        var text = string.IsNullOrWhiteSpace(title)
            ? message
            : string.IsNullOrWhiteSpace(message) ? title : $"{title}: {message}";

        if (method is "notify" or "setStatus" or "setWidget" or "setTitle")
        {
            _sink?.Part(new JsonObject
            {
                ["kind"] = "system",
                ["code"] = method,
                ["text"] = text,
            });
            return;
        }

        _pendingUiMethods[id] = method;

        var askKind = string.Equals(method, "confirm", StringComparison.OrdinalIgnoreCase)
            ? "permission"
            : "question";

        var options = new JsonArray();
        if (string.Equals(method, "confirm", StringComparison.OrdinalIgnoreCase))
        {
            options.Add("Allow");
            options.Add("Deny");
        }
        else if (msg["options"] is JsonArray rawOptions)
        {
            foreach (var opt in rawOptions)
            {
                if (opt is JsonValue jv && jv.TryGetValue<string>(out var s))
                {
                    options.Add(s);
                }
                else if (opt is JsonObject optObj)
                {
                    var label = optObj["label"]?.GetValue<string>() ?? optObj["value"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(label))
                    {
                        options.Add(label);
                    }
                }
            }
        }

        _sink?.Asked(new JsonObject
        {
            ["id"] = id,
            ["kind"] = askKind,
            ["text"] = text,
            ["options"] = options,
        });
    }

    private void ScheduleAgentEndFallback()
    {
        CancellationToken token;
        lock (_turnLock)
        {
            if (_turnEndedEmitted)
            {
                return;
            }
            CancelAgentEndFallbackLocked();
            _agentEndFallbackCts = new CancellationTokenSource();
            token = _agentEndFallbackCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(AgentEndGracePeriod, token).ConfigureAwait(false);
                await FinalizeTurnAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Cancelled because agent_settled arrived or adapter closed.
            }
        });
    }

    private async Task FinalizeTurnAsync()
    {
        string? existingTurnRef;
        lock (_turnLock)
        {
            CancelAgentEndFallbackLocked();
            if (_turnEndedEmitted)
            {
                return;
            }
            existingTurnRef = _currentTurnRef;
        }

        if (string.IsNullOrWhiteSpace(existingTurnRef))
        {
            await RefreshCurrentTurnRefAsync().ConfigureAwait(false);
        }

        string reason;
        string? error;
        string? turnRef;
        lock (_turnLock)
        {
            if (_turnEndedEmitted)
            {
                return;
            }

            _turnEndedEmitted = true;
            _turnActive = false;
            _turnStartedEmitted = false;
            reason = _turnAborted
                ? "interrupted"
                : _turnError is not null ? "error" : "stop";
            error = _turnError;
            turnRef = _currentTurnRef;
        }

        JsonObject? limit = null;
        if (error is not null && IsRateLimitError(error))
        {
            limit = new JsonObject();
        }

        _sink?.TurnEnded(reason, error: error, limit: limit, turnRef: turnRef);
    }

    private async Task RefreshCurrentTurnRefAsync()
    {
        if (_closing)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var entries = await FetchForkMessagesAsync(cts.Token).ConfigureAwait(false);
            if (entries.Count > 0)
            {
                lock (_turnLock)
                {
                    _currentTurnRef = entries[^1];
                }
            }
        }
        catch
        {
            // Best-effort turnRef lookup.
        }
    }

    private async Task<List<string>> FetchForkMessagesAsync(CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        var id = $"rpc-{Interlocked.Increment(ref _rpcSeq)}";
        var payload = new JsonObject
        {
            ["id"] = id,
            ["type"] = "get_fork_messages",
        };

        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpc[id] = tcs;

        using var reg = cancellationToken.Register(() =>
        {
            if (_pendingRpc.TryRemove(id, out var pending))
            {
                pending.TrySetCanceled(cancellationToken);
            }
        });

        try
        {
            await WriteJsonLineAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _pendingRpc.TryRemove(id, out _);
            throw;
        }

        var response = await tcs.Task.ConfigureAwait(false);
        if (response["success"]?.GetValueKind() == JsonValueKind.False)
        {
            return ids;
        }

        JsonArray? items = response["data"] as JsonArray;
        if (items is null && response["data"] is JsonObject dataObj)
        {
            items = dataObj["messages"] as JsonArray;
        }

        if (items is not null)
        {
            foreach (var item in items)
            {
                var entryId = (item as JsonObject)?["entryId"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(entryId))
                {
                    ids.Add(entryId);
                }
            }
        }

        return ids;
    }

    private void HandleProcessEof()
    {
        int? exitCode = null;
        try
        {
            if (_process is not null && _process.HasExited)
            {
                exitCode = _process.ExitCode;
            }
        }
        catch
        {
            // Process may already be disposed.
        }

        var stderrTail = GetStderrTail();
        var exitMsg = exitCode is not null
            ? $"Pi RPC process exited unexpectedly (code {exitCode}){(string.IsNullOrWhiteSpace(stderrTail) ? "" : ": " + stderrTail)}"
            : $"Pi RPC process exited unexpectedly{(string.IsNullOrWhiteSpace(stderrTail) ? "" : ": " + stderrTail)}";

        FailAllPendingRpc(new IOException(exitMsg));

        if (_closing)
        {
            return;
        }

        bool emitError = false;
        lock (_turnLock)
        {
            CancelAgentEndFallbackLocked();
            if (_turnActive && !_turnEndedEmitted)
            {
                _turnEndedEmitted = true;
                _turnActive = false;
                _turnStartedEmitted = false;
                emitError = true;
            }
        }

        if (emitError)
        {
            _sink?.TurnEnded("error", error: exitMsg);
        }
    }

    private async Task ReadStderrLoopAsync(StreamReader stderr, CancellationToken cancellationToken)
    {
        var buffer = new char[1024];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await stderr.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                lock (_stderrLock)
                {
                    _stderrTail.Append(buffer, 0, read);
                    if (_stderrTail.Length > 2048)
                    {
                        _stderrTail.Remove(0, _stderrTail.Length - 2048);
                    }
                }
            }
        }
        catch
        {
            // Ignore stderr read failures on shutdown.
        }
    }

    private string GetStderrTail()
    {
        lock (_stderrLock)
        {
            return _stderrTail.ToString().Trim();
        }
    }

    private void CancelAgentEndFallbackLocked()
    {
        if (_agentEndFallbackCts is null)
        {
            return;
        }

        try
        {
            _agentEndFallbackCts.Cancel();
        }
        catch
        {
            // Ignore cancellation errors.
        }

        _agentEndFallbackCts.Dispose();
        _agentEndFallbackCts = null;
    }

    private void FailAllPendingRpc(Exception ex)
    {
        foreach (var (key, tcs) in _pendingRpc)
        {
            if (_pendingRpc.TryRemove(key, out _))
            {
                tcs.TrySetException(ex);
            }
        }
    }

    private static async Task AwaitTaskSafelyAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // Ignore reader shutdown errors/timeouts.
        }
    }

    private static bool IsRateLimitError(string error) =>
        error.Contains("429", StringComparison.OrdinalIgnoreCase)
        || error.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
        || error.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
        || error.Contains("too many requests", StringComparison.OrdinalIgnoreCase)
        || error.Contains("quota", StringComparison.OrdinalIgnoreCase);

    private static string ExtractReplyString(JsonNode? reply, string? text)
    {
        if (reply is JsonValue jv && jv.TryGetValue<string>(out var s))
        {
            return s;
        }
        if (reply is JsonArray arr && arr.Count > 0 && arr[0] is JsonValue first && first.TryGetValue<string>(out var firstStr))
        {
            return firstStr;
        }
        return text ?? "";
    }

    private static string ExtractToolResultText(JsonNode? node)
    {
        if (node is null)
        {
            return "";
        }

        if (node is JsonValue jv && jv.TryGetValue<string>(out var s))
        {
            return s;
        }

        if (node is JsonObject obj && obj["content"] is JsonArray content)
        {
            var sb = new StringBuilder();
            foreach (var item in content)
            {
                if (item is JsonObject part && part["text"] is JsonValue tv && tv.TryGetValue<string>(out var text))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }
                    sb.Append(text);
                }
            }
            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        return node.ToJsonString();
    }

    private static long GetLong(JsonObject? obj, string key)
    {
        if (obj is null || obj[key] is not JsonValue jv)
        {
            return 0;
        }

        if (jv.TryGetValue<long>(out var l))
        {
            return l;
        }
        if (jv.TryGetValue<double>(out var d))
        {
            return (long)Math.Round(d);
        }
        return 0;
    }

    private static bool TryGetInt(JsonObject? obj, string key, out int value)
    {
        value = 0;
        if (obj is null || obj[key] is not JsonValue jv)
        {
            return false;
        }

        if (jv.TryGetValue<int>(out value))
        {
            return true;
        }
        if (jv.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue)
        {
            value = (int)l;
            return true;
        }
        return false;
    }

    private static double GetDouble(JsonObject? obj, string key)
    {
        if (obj is null || obj[key] is not JsonValue jv)
        {
            return 0;
        }

        if (jv.TryGetValue<double>(out var d))
        {
            return d;
        }
        if (jv.TryGetValue<long>(out var l))
        {
            return l;
        }
        return 0;
    }

    private sealed record ToolExecutionState(string Name, JsonNode Input);
}
