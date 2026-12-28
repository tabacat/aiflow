using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.Service.Lsp;

/// <summary>
/// Minimal JSON-RPC 2.0 LSP client over raw byte streams (<c>Content-Length</c> framing).
/// Handles server-to-client requests (including <c>csharp-ls</c> handshake requests), tracks <c>$/progress</c>
/// and <c>textDocument/publishDiagnostics</c>, and keeps opened files synced via <c>didOpen</c>/<c>didChange</c>.
/// </summary>
public sealed class LspClient : IAsyncDisposable, IDisposable
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    private readonly Stream _stdin;
    private readonly Stream _stdout;
    private readonly LspProcess? _process;
    private readonly Action? _onDispose;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly ConcurrentDictionary<string, JsonArray> _diagnostics = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _diagWaiters = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _activeProgress = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Ticks, long Length, int Version)> _opened = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _readerCts = new();
    private readonly Task _readerTask;
    private readonly Lock _progressLock = new();
    private TaskCompletionSource<bool>? _progressIdle;
    private long _nextId;
    private int _disposed;

    public LspClient(string rootPath, LspProcess process)
        : this(rootPath, process.Stdin, process.Stdout, process, null)
    {
    }

    public LspClient(string rootPath, Stream stdin, Stream stdout, Action? onDispose = null)
        : this(rootPath, stdin, stdout, null, onDispose)
    {
    }

    private LspClient(string rootPath, Stream stdin, Stream stdout, LspProcess? process, Action? onDispose)
    {
        RootPath = Path.GetFullPath(rootPath);
        RootUri = PathToUri(RootPath);
        _stdin = stdin;
        _stdout = stdout;
        _process = process;
        _onDispose = onDispose;
        _readerTask = Task.Run(ReadLoopAsync);
    }

    public string RootPath { get; }

    public string RootUri { get; }

    public bool SupportsPullDiagnostics { get; private set; }

    public bool HasActiveProgress => !_activeProgress.IsEmpty;

    public bool IsAlive => Volatile.Read(ref _disposed) == 0 && (_process is null || !_process.HasExited) && !_readerTask.IsCompleted;

    public string RecentStderr => _process?.RecentStderr ?? string.Empty;

    /// <summary>Converts a local file path to a <c>file://</c> URI.</summary>
    public static string PathToUri(string fullPath) => new Uri(Path.GetFullPath(fullPath)).AbsoluteUri;

    /// <summary>Converts a <c>file://</c> URI back to a local path.</summary>
    public static string UriToPath(string uri)
    {
        try
        {
            var path = new Uri(uri).LocalPath;
            // Servers like typescript-language-server emit file:///c%3A/..., which Uri.LocalPath decodes as /c:/... on Windows.
            if (OperatingSystem.IsWindows() && path.Length >= 3 && path[0] is '\\' or '/' && char.IsAsciiLetter(path[1]) && path[2] == ':')
            {
                path = Path.GetFullPath(path[1..]);
            }

            return path;
        }
        catch (UriFormatException)
        {
            return uri;
        }
    }

    /// <summary>Runs the LSP <c>initialize</c> / <c>initialized</c> handshake.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var initParams = new JsonObject
        {
            ["processId"] = Environment.ProcessId,
            ["rootPath"] = RootPath,
            ["rootUri"] = RootUri,
            ["workspaceFolders"] = new JsonArray(new JsonObject
            {
                ["uri"] = RootUri,
                ["name"] = Path.GetFileName(RootPath),
            }),
            ["capabilities"] = new JsonObject
            {
                ["textDocument"] = new JsonObject
                {
                    ["synchronization"] = new JsonObject
                    {
                        ["dynamicRegistration"] = false,
                        ["willSave"] = false,
                        ["didSave"] = false,
                    },
                    ["definition"] = new JsonObject { ["dynamicRegistration"] = false, ["linkSupport"] = true },
                    ["references"] = new JsonObject { ["dynamicRegistration"] = false },
                    ["hover"] = new JsonObject
                    {
                        ["dynamicRegistration"] = false,
                        ["contentFormat"] = new JsonArray("markdown", "plaintext"),
                    },
                    ["documentSymbol"] = new JsonObject
                    {
                        ["dynamicRegistration"] = false,
                        ["hierarchicalDocumentSymbolSupport"] = true,
                    },
                    ["diagnostic"] = new JsonObject { ["dynamicRegistration"] = false },
                    ["publishDiagnostics"] = new JsonObject(),
                },
                ["workspace"] = new JsonObject
                {
                    ["workspaceFolders"] = true,
                    ["configuration"] = true,
                    ["symbol"] = new JsonObject { ["dynamicRegistration"] = false },
                },
                ["window"] = new JsonObject
                {
                    ["workDoneProgress"] = true,
                },
            },
        };

        var result = await RequestAsync("initialize", initParams, ct).ConfigureAwait(false);
        SupportsPullDiagnostics = result?["capabilities"]?["diagnosticProvider"] is not null;
        await NotifyAsync("initialized", new JsonObject(), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Ensures <paramref name="fullPath"/> is open in the language server and up to date with disk
    /// (sending <c>didOpen</c> on first access or full <c>didChange</c> when mtime/length changed).
    /// </summary>
    public async Task EnsureSyncedAsync(string fullPath, CancellationToken ct = default)
    {
        var normalized = Path.GetFullPath(fullPath);
        var info = new FileInfo(normalized);
        var ticks = info.LastWriteTimeUtc.Ticks;
        var length = info.Length;
        var uri = PathToUri(normalized);

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_opened.TryGetValue(normalized, out var state))
            {
                if (state.Ticks == ticks && state.Length == length)
                {
                    return;
                }

                var updatedText = await File.ReadAllTextAsync(normalized, ct).ConfigureAwait(false);
                var nextVersion = state.Version + 1;
                await NotifyAsync("textDocument/didChange", new JsonObject
                {
                    ["textDocument"] = new JsonObject
                    {
                        ["uri"] = uri,
                        ["version"] = nextVersion,
                    },
                    ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = updatedText }),
                }, ct).ConfigureAwait(false);
                _opened[normalized] = (ticks, length, nextVersion);
                return;
            }

            var text = await File.ReadAllTextAsync(normalized, ct).ConfigureAwait(false);
            await NotifyAsync("textDocument/didOpen", new JsonObject
            {
                ["textDocument"] = new JsonObject
                {
                    ["uri"] = uri,
                    ["languageId"] = LspConfig.LanguageId(normalized),
                    ["version"] = 1,
                    ["text"] = text,
                },
            }, ct).ConfigureAwait(false);
            _opened[normalized] = (ticks, length, 1);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Sends an LSP request and returns its <c>result</c> node (or throws on LSP error / timeout).</summary>
    public async Task<JsonNode?> RequestAsync(string method, JsonNode? @params, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var reg = ct.Register(() =>
        {
            if (_pending.TryRemove(id, out var pending))
            {
                pending.TrySetCanceled(ct);
            }
        });

        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
        };
        if (@params is not null)
        {
            payload["params"] = @params;
        }

        try
        {
            await SendRawAsync(payload, ct).ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }

        var response = await tcs.Task.ConfigureAwait(false);
        if (response["error"] is JsonObject err)
        {
            var code = JsonRead.Int(err["code"]) ?? -32603;
            var msg = JsonRead.AsString(err["message"]) ?? "LSP error";
            throw new InvalidOperationException($"LSP {method} failed ({code}): {msg}");
        }

        return response["result"];
    }

    /// <summary>Sends an LSP notification (no response expected).</summary>
    public Task NotifyAsync(string method, JsonNode? @params, CancellationToken ct = default)
    {
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (@params is not null)
        {
            payload["params"] = @params;
        }

        return SendRawAsync(payload, ct);
    }

    /// <summary>Waits briefly for active <c>$/progress</c> work items (e.g., <c>csharp-ls</c> indexing) to finish.</summary>
    public async Task WaitForProgressAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        if (_activeProgress.IsEmpty)
        {
            return;
        }

        TaskCompletionSource<bool> waiter;
        lock (_progressLock)
        {
            if (_activeProgress.IsEmpty)
            {
                return;
            }

            _progressIdle ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waiter = _progressIdle;
        }

        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        delayCts.CancelAfter(timeout);
        try
        {
            await waiter.Task.WaitAsync(delayCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Returns cached <c>publishDiagnostics</c> for <paramref name="uri"/>, optionally waiting briefly if none arrived yet.</summary>
    public async Task<JsonArray> WaitForDiagnosticsAsync(string uri, TimeSpan timeout, CancellationToken ct = default)
    {
        var key = NormalizeUriKey(uri);
        if (_diagnostics.TryGetValue(key, out var existing))
        {
            return (JsonArray)existing.DeepClone();
        }

        var waiter = _diagWaiters.GetOrAdd(key, _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        if (_diagnostics.TryGetValue(key, out existing))
        {
            return (JsonArray)existing.DeepClone();
        }

        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        delayCts.CancelAfter(timeout);
        try
        {
            await waiter.Task.WaitAsync(delayCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        return _diagnostics.TryGetValue(key, out var arrived) ? (JsonArray)arrived.DeepClone() : [];
    }

    /// <summary>Sends LSP <c>shutdown</c> + <c>exit</c> with a short timeout, then disposes the process.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_process is null || !_process.HasExited)
        {
            try
            {
                using var shutdownCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                await RequestAsync("shutdown", null, shutdownCts.Token).ConfigureAwait(false);
                await NotifyAsync("exit", null, shutdownCts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        CleanupResources();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CleanupResources();
    }

    private void CleanupResources()
    {
        _readerCts.Cancel();
        foreach (var (_, tcs) in _pending)
        {
            tcs.TrySetCanceled();
        }

        _pending.Clear();
        _process?.Dispose();
        _onDispose?.Invoke();
        _writeLock.Dispose();
        _syncLock.Dispose();
        _readerCts.Dispose();
    }

    private async Task SendRawAsync(JsonObject message, CancellationToken ct)
    {
        var body = Utf8.GetBytes(AiflowJson.Line(message));
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stdin.WriteAsync(header, ct).ConfigureAwait(false);
            await _stdin.WriteAsync(body, ct).ConfigureAwait(false);
            await _stdin.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            using var buffered = new BufferedStream(_stdout);
            while (!_readerCts.IsCancellationRequested)
            {
                var length = await ReadContentLengthAsync(buffered, _readerCts.Token).ConfigureAwait(false);
                if (length is null)
                {
                    break;
                }

                var body = new byte[length.Value];
                await ReadExactlyAsync(buffered, body, _readerCts.Token).ConfigureAwait(false);
                JsonNode? parsed;
                try
                {
                    parsed = AiflowJson.Parse(Utf8.GetString(body));
                }
                catch (JsonException)
                {
                    continue;
                }

                if (parsed is JsonObject msg)
                {
                    HandleIncoming(msg);
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or EndOfStreamException)
        {
        }
        finally
        {
            foreach (var (_, tcs) in _pending)
            {
                tcs.TrySetException(new IOException("LSP server exited unexpectedly."));
            }

            _pending.Clear();
        }
    }

    private void HandleIncoming(JsonObject msg)
    {
        var hasId = msg.ContainsKey("id") && msg["id"] is not null;
        var method = JsonRead.AsString(msg["method"]);

        if (hasId && method is not null)
        {
            // Server-to-client request: answer immediately so servers like csharp-ls never stall.
            var id = msg["id"]!.DeepClone();
            var @params = msg["params"] as JsonObject;
            var result = AnswerServerRequest(method, @params);
            _ = Task.Run(async () =>
            {
                try
                {
                    await SendRawAsync(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["result"] = result,
                    }, _readerCts.Token).ConfigureAwait(false);
                }
                catch
                {
                }
            }, CancellationToken.None);
            return;
        }

        if (hasId)
        {
            if (JsonRead.Int(msg["id"]) is { } id && _pending.TryRemove(id, out var tcs))
            {
                tcs.TrySetResult(msg);
            }

            return;
        }

        if (method == "textDocument/publishDiagnostics" && msg["params"] is JsonObject diagParams)
        {
            if (JsonRead.AsString(diagParams["uri"]) is { Length: > 0 } uri && diagParams["diagnostics"] is JsonArray diags)
            {
                var key = NormalizeUriKey(uri);
                _diagnostics[key] = (JsonArray)diags.DeepClone();
                if (_diagWaiters.TryRemove(key, out var waiter))
                {
                    waiter.TrySetResult(true);
                }
            }
        }
        else if (method == "$/progress" && msg["params"] is JsonObject progParams)
        {
            var tokenKey = progParams["token"]?.ToJsonString() ?? string.Empty;
            var kind = JsonRead.AsString(progParams["value"]?["kind"]);
            if (kind == "begin")
            {
                _activeProgress[tokenKey] = 0;
            }
            else if (kind == "end")
            {
                _activeProgress.TryRemove(tokenKey, out _);
                if (_activeProgress.IsEmpty)
                {
                    lock (_progressLock)
                    {
                        _progressIdle?.TrySetResult(true);
                        _progressIdle = null;
                    }
                }
            }
        }
    }

    private JsonNode? AnswerServerRequest(string method, JsonObject? @params) => method switch
    {
        "workspace/configuration" => BuildConfigurationReply(@params),
        "workspace/workspaceFolders" => new JsonArray(new JsonObject
        {
            ["uri"] = RootUri,
            ["name"] = Path.GetFileName(RootPath),
        }),
        "client/registerCapability"
            or "client/unregisterCapability"
            or "window/workDoneProgress/create"
            or "window/showMessageRequest" => null,
        _ => null,
    };

    private static JsonArray BuildConfigurationReply(JsonObject? @params)
    {
        var count = @params?["items"] is JsonArray items ? items.Count : 0;
        var reply = new JsonArray();
        for (var i = 0; i < count; i++)
        {
            reply.Add((JsonNode?)null);
        }

        return reply;
    }

    private static string NormalizeUriKey(string uri)
    {
        try
        {
            var path = Path.GetFullPath(UriToPath(uri));
            return OperatingSystem.IsWindows() ? path.ToLowerInvariant() : path;
        }
        catch (Exception e) when (e is UriFormatException or ArgumentException)
        {
            return uri;
        }
    }

    private static async Task<int?> ReadContentLengthAsync(Stream stream, CancellationToken ct)
    {
        var lineBytes = new List<byte>(64);
        var buf = new byte[1];
        int? contentLength = null;

        while (true)
        {
            lineBytes.Clear();
            while (true)
            {
                var read = await stream.ReadAsync(buf.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }

                var b = buf[0];
                if (b == (byte)'\n')
                {
                    break;
                }

                if (b != (byte)'\r')
                {
                    lineBytes.Add(b);
                }
            }

            if (lineBytes.Count == 0)
            {
                if (contentLength is not null)
                {
                    return contentLength;
                }

                continue;
            }

            var header = Encoding.ASCII.GetString(lineBytes.ToArray());
            const string prefix = "Content-Length:";
            if (header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(header[prefix.Length..].Trim(), out var parsed)
                && parsed >= 0)
            {
                contentLength = parsed;
            }
        }
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("Unexpected EOF while reading LSP message body.");
            }

            offset += read;
        }
    }
}
