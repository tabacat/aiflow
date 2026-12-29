using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Service.Mcp;

namespace Aiflow.Service.Lsp;

/// <summary>
/// Built-in stdio MCP server (<c>aiflow lsp-mcp [--cwd &lt;dir&gt;] [--plugin]</c>) exposing read-only LSP navigation
/// tools (<c>lsp_definition</c>, <c>lsp_references</c>, <c>lsp_symbols</c>, <c>lsp_hover</c>, <c>lsp_diagnostics</c>).
/// With <c>--plugin</c> and non-empty <c>AIFLOW_SESSION</c>, steps aside with zero tools so managed sessions never
/// duplicate <c>aiflow-lsp</c>.
/// </summary>
public sealed class LspMcpServer : IDisposable
{
    private const int DefaultLimit = 50;
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan WarmupWait = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan PushDiagWait = TimeSpan.FromMilliseconds(800);

    private readonly string _cwd;
    private readonly bool _explicitCwd;
    private readonly bool _stepAside;
    private readonly LspConfig _config;
    private readonly LspPool _pool;
    private readonly bool _ownsPool;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _calls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _clientRequests = new(StringComparer.Ordinal);
    private readonly Lock _writing = new();
    private string _workspaceRoot;
    private bool _clientSupportsRoots;
    private long _nextServerReqId;
    private Task? _rootsTask;

    public LspMcpServer(string cwd, bool plugin, Func<string, string?>? env = null, LspConfig? config = null, LspPool? pool = null, bool explicitCwd = false)
    {
        _cwd = Path.GetFullPath(string.IsNullOrWhiteSpace(cwd) ? Directory.GetCurrentDirectory() : cwd);
        _workspaceRoot = _cwd;
        _explicitCwd = explicitCwd;
        var getEnv = env ?? Environment.GetEnvironmentVariable;
        _stepAside = plugin && (!string.IsNullOrWhiteSpace(getEnv("TAKT_SESSION")) || !string.IsNullOrWhiteSpace(getEnv("AIFLOW_SESSION")));
        _config = config ?? LspConfig.Load(_cwd);
        _pool = pool ?? new LspPool(_config);
        _ownsPool = pool is null;
    }

    private string WorkspaceRoot => Volatile.Read(ref _workspaceRoot);

    /// <summary>Parses <c>lsp-mcp [--cwd &lt;dir&gt;] [--plugin]</c> arguments and runs the server over stdio.</summary>
    public static int Run(IReadOnlyList<string> args, Stream stdin, TextWriter stdout, TextWriter stderr, Func<string, string?>? env = null)
    {
        var cwd = Directory.GetCurrentDirectory();
        var explicitCwd = false;
        var plugin = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--cwd" when i + 1 < args.Count:
                    cwd = args[++i];
                    explicitCwd = true;
                    break;
                case "--plugin":
                    plugin = true;
                    break;
                default:
                    stderr.Write($"takt {LspMcp.Command}: unknown argument '{args[i]}'\n");
                    return 2;
            }
        }

        using var server = new LspMcpServer(cwd, plugin, env, explicitCwd: explicitCwd);
        return server.Serve(stdin, stdout);
    }

    /// <summary>Serves MCP JSON-RPC messages until <paramref name="stdin"/> ends, then shuts down all LSP children.</summary>
    public int Serve(Stream stdin, TextWriter stdout)
    {
        using var stop = new CancellationTokenSource();
        void Send(JsonObject answer)
        {
            lock (_writing)
            {
                if (!stop.IsCancellationRequested)
                {
                    McpLines.Write(stdout, answer);
                }
            }
        }

        try
        {
            McpLines.Read(stdin, message => Handle(message, Send, stop.Token), Send);
        }
        finally
        {
            lock (_writing)
            {
                stop.Cancel();
            }

            foreach (var (_, pending) in _clientRequests)
            {
                pending.TrySetCanceled();
            }

            if (_ownsPool)
            {
                _pool.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }

        return 0;
    }

    /// <summary>The MCP tool definitions exposed by this server (empty when stepping aside in plugin mode).</summary>
    public JsonArray ToolList()
    {
        if (_stepAside)
        {
            return [];
        }

        static JsonObject Tool(string name, string description, JsonObject properties, params string[] required)
        {
            var schema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["additionalProperties"] = false,
            };
            if (required.Length > 0)
            {
                schema["required"] = new JsonArray([.. required.Select(r => (JsonNode?)r)]);
            }

            return new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["inputSchema"] = schema,
            };
        }

        static JsonObject Str(string desc) => new() { ["type"] = "string", ["description"] = desc };
        static JsonObject Int(string desc) => new() { ["type"] = "integer", ["description"] = desc };
        static JsonObject Bool(string desc) => new() { ["type"] = "boolean", ["description"] = desc };

        return
        [
            Tool(
                LspMcp.Definition,
                "Go to definition of a symbol at file:line (1-based). Pass optional column (1-based) or symbol name to locate the column within line ± 2.",
                new JsonObject
                {
                    ["file"] = Str("Path to the file (relative to workspace root or absolute)."),
                    ["line"] = Int("1-based line number."),
                    ["column"] = Int("Optional 1-based column number."),
                    ["symbol"] = Str("Optional symbol name to fuzzy-match within line ± 2."),
                },
                "file", "line"),
            Tool(
                LspMcp.References,
                "Find all references to a symbol at file:line (1-based). Returns deduplicated path:line previews.",
                new JsonObject
                {
                    ["file"] = Str("Path to the file (relative to workspace root or absolute)."),
                    ["line"] = Int("1-based line number."),
                    ["column"] = Int("Optional 1-based column number."),
                    ["symbol"] = Str("Optional symbol name to fuzzy-match within line ± 2."),
                    ["includeDeclaration"] = Bool("Include the declaration itself (default true)."),
                    ["limit"] = Int("Maximum number of references to return (default 50)."),
                },
                "file", "line"),
            Tool(
                LspMcp.Symbols,
                "List document symbols for a file, or search workspace symbols by query.",
                new JsonObject
                {
                    ["file"] = Str("Optional file path for document symbols."),
                    ["query"] = Str("Optional symbol name query for workspace/symbol search."),
                    ["limit"] = Int("Maximum number of symbols to return (default 50)."),
                }),
            Tool(
                LspMcp.Hover,
                "Get concise type/signature hover documentation for a symbol at file:line (1-based).",
                new JsonObject
                {
                    ["file"] = Str("Path to the file (relative to workspace root or absolute)."),
                    ["line"] = Int("1-based line number."),
                    ["column"] = Int("Optional 1-based column number."),
                    ["symbol"] = Str("Optional symbol name to fuzzy-match within line ± 2."),
                },
                "file", "line"),
            Tool(
                LspMcp.Diagnostics,
                "Get compiler/linter diagnostics (errors, warnings) for a file.",
                new JsonObject
                {
                    ["file"] = Str("Path to the file (relative to workspace root or absolute)."),
                    ["severity"] = Str("Optional exact severity filter: error, warning, info, hint."),
                },
                "file"),
        ];
    }

    public void Dispose()
    {
        if (_ownsPool)
        {
            _pool.Dispose();
        }
    }

    private void Handle(JsonObject message, Action<JsonObject> send, CancellationToken stop)
    {
        var args = message["params"] as JsonObject ?? [];
        var method = JsonRead.AsString(message["method"]);

        // Response to a server-to-client request (e.g. roots/list)
        if (message["id"] is { } respId && method is null)
        {
            if (_clientRequests.TryRemove(respId.ToJsonString(), out var waiter))
            {
                waiter.TrySetResult(message);
            }

            return;
        }

        if (message["id"] is not { } id)
        {
            if (method == "notifications/cancelled"
                && args["requestId"] is { } cancelled
                && _calls.TryRemove(cancelled.ToJsonString(), out var call))
            {
                call.Cancel();
            }
            else if (method == "notifications/roots/list_changed"
                && _clientSupportsRoots && !_explicitCwd && !_stepAside)
            {
                RequestRoots(send, stop);
            }

            return;
        }

        switch (method)
        {
            case "initialize":
                _clientSupportsRoots = args["capabilities"]?["roots"] is not null;
                send(McpLines.Result(id, new JsonObject
                {
                    ["protocolVersion"] = McpLines.Protocol(args),
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = LspMcp.ManagedServer, ["version"] = BuildInfo.Current },
                }));
                if (_clientSupportsRoots && !_explicitCwd && !_stepAside)
                {
                    RequestRoots(send, stop);
                }

                break;
            case "ping":
                send(McpLines.Result(id, []));
                break;
            case "tools/list":
                send(McpLines.Result(id, new JsonObject { ["tools"] = ToolList() }));
                break;
            case "tools/call":
                var key = id.ToJsonString();
                var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
                _calls[key] = cancel;
                _ = Task.Run(async () =>
                {
                    JsonObject result;
                    try
                    {
                        var name = JsonRead.AsString(args["name"]) ?? string.Empty;
                        var toolArgs = args["arguments"] as JsonObject ?? [];
                        result = await CallToolAsync(name, toolArgs, cancel.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        result = McpLines.Text("LSP request cancelled.", isError: true);
                    }
                    catch (Exception e)
                    {
                        result = McpLines.Text($"LSP error: {e.Message}. Use ast-grep (sg) or rg instead.", isError: true);
                    }

                    var answer = McpLines.Result(id, result);
                    if (_calls.TryRemove(KeyValuePair.Create(key, cancel)))
                    {
                        send(answer);
                        cancel.Dispose();
                    }
                }, CancellationToken.None);
                break;
            default:
                send(McpLines.Error(id, -32601, $"method not found: {JsonRead.Str(message["method"])}"));
                break;
        }
    }

    private void RequestRoots(Action<JsonObject> send, CancellationToken stop)
    {
        var reqId = $"aiflow-roots-{Interlocked.Increment(ref _nextServerReqId)}";
        var idNode = JsonValue.Create(reqId)!;
        var key = idNode.ToJsonString();
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _clientRequests[key] = tcs;

        send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode,
            ["method"] = "roots/list",
        });

        _rootsTask = Task.Run(async () =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                var reply = await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                if (reply["result"] is JsonObject result && result["roots"] is JsonArray roots)
                {
                    foreach (var node in roots)
                    {
                        if (JsonRead.AsString(node?["uri"]) is { Length: > 0 } uri)
                        {
                            var path = LspClient.UriToPath(uri);
                            if (Directory.Exists(path))
                            {
                                Volatile.Write(ref _workspaceRoot, Path.GetFullPath(path));
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
            {
            }
            finally
            {
                _clientRequests.TryRemove(key, out _);
            }
        }, CancellationToken.None);
    }

    private async Task<JsonObject> CallToolAsync(string name, JsonObject args, CancellationToken ct)
    {
        if (_stepAside)
        {
            return McpLines.Text("Plugin LSP server is inactive inside a managed aiflow session; use aiflow-lsp instead.", isError: true);
        }

        if (_rootsTask is { IsCompleted: false } rootsTask)
        {
            try
            {
                await rootsTask.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallTimeout);

        return name switch
        {
            LspMcp.Definition => await DefinitionAsync(args, timeout.Token).ConfigureAwait(false),
            LspMcp.References => await ReferencesAsync(args, timeout.Token).ConfigureAwait(false),
            LspMcp.Symbols => await SymbolsAsync(args, timeout.Token).ConfigureAwait(false),
            LspMcp.Hover => await HoverAsync(args, timeout.Token).ConfigureAwait(false),
            LspMcp.Diagnostics => await DiagnosticsAsync(args, timeout.Token).ConfigureAwait(false),
            _ => McpLines.Text($"Unknown tool: {name}", isError: true),
        };
    }

    private async Task<JsonObject> DefinitionAsync(JsonObject args, CancellationToken ct)
    {
        var (fullPath, line, col, err) = ResolvePosition(args);
        if (err is not null)
        {
            return McpLines.Text(err, isError: true);
        }

        var (client, fallback) = await _pool.GetForFileAsync(fullPath!, WorkspaceRoot, ct).ConfigureAwait(false);
        if (client is null)
        {
            return McpLines.Text(fallback!);
        }

        await client.EnsureSyncedAsync(fullPath!, ct).ConfigureAwait(false);
        var reqParams = TextDocPosition(fullPath!, line, col);
        var res = await RequestWithWarmupAsync(client, "textDocument/definition", reqParams, IsEmptyLocations, ct).ConfigureAwait(false);
        var locs = ExtractLocations(res);
        if (locs.Count == 0)
        {
            return McpLines.Text("No definition found.");
        }

        return McpLines.Text(FormatLocations(locs, includeColumn: true, limit: 20));
    }

    private async Task<JsonObject> ReferencesAsync(JsonObject args, CancellationToken ct)
    {
        var (fullPath, line, col, err) = ResolvePosition(args);
        if (err is not null)
        {
            return McpLines.Text(err, isError: true);
        }

        var includeDecl = args["includeDeclaration"] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;
        var limit = Math.Clamp((int)(JsonRead.Int(args["limit"]) ?? DefaultLimit), 1, 200);

        var (client, fallback) = await _pool.GetForFileAsync(fullPath!, WorkspaceRoot, ct).ConfigureAwait(false);
        if (client is null)
        {
            return McpLines.Text(fallback!);
        }

        await client.EnsureSyncedAsync(fullPath!, ct).ConfigureAwait(false);
        var reqParams = TextDocPosition(fullPath!, line, col);
        reqParams["context"] = new JsonObject { ["includeDeclaration"] = includeDecl };
        var res = await RequestWithWarmupAsync(client, "textDocument/references", reqParams, IsEmptyLocations, ct).ConfigureAwait(false);
        var locs = ExtractLocations(res);
        if (locs.Count == 0)
        {
            return McpLines.Text("No references found.");
        }

        return McpLines.Text(FormatLocations(locs, includeColumn: false, limit: limit));
    }

    private async Task<JsonObject> SymbolsAsync(JsonObject args, CancellationToken ct)
    {
        var file = JsonRead.AsString(args["file"]);
        var query = JsonRead.AsString(args["query"]);
        var limit = Math.Clamp((int)(JsonRead.Int(args["limit"]) ?? DefaultLimit), 1, 200);

        if (!string.IsNullOrWhiteSpace(file))
        {
            var fullPath = ResolveFilePath(file);
            if (!File.Exists(fullPath))
            {
                return McpLines.Text($"File not found: {file}", isError: true);
            }

            var (client, fallback) = await _pool.GetForFileAsync(fullPath, WorkspaceRoot, ct).ConfigureAwait(false);
            if (client is null)
            {
                return McpLines.Text(fallback!);
            }

            await client.EnsureSyncedAsync(fullPath, ct).ConfigureAwait(false);
            var reqParams = new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = LspClient.PathToUri(fullPath) } };
            var res = await RequestWithWarmupAsync(client, "textDocument/documentSymbol", reqParams, IsEmptyArray, ct).ConfigureAwait(false);
            if (res is not JsonArray arr || arr.Count == 0)
            {
                return McpLines.Text("No symbols found.");
            }

            var lines = new List<string>();
            CollectDocumentSymbols(arr, 0, lines, limit);
            return McpLines.Text(string.Join('\n', lines));
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return McpLines.Text("Provide either 'file' (for document symbols) or 'query' (for workspace symbols).", isError: true);
        }

        var clients = _pool.ActiveClients();
        if (clients.Count == 0)
        {
            return McpLines.Text("No language server is active yet for workspace/symbol search. Call lsp_symbols with a 'file' path first, or use ast-grep (sg) / rg.");
        }

        var matches = new List<string>();
        foreach (var client in clients)
        {
            try
            {
                var res = await RequestWithWarmupAsync(client, "workspace/symbol", new JsonObject { ["query"] = query }, IsEmptyArray, ct).ConfigureAwait(false);
                if (res is not JsonArray arr)
                {
                    continue;
                }

                foreach (var node in arr)
                {
                    if (matches.Count >= limit)
                    {
                        break;
                    }

                    if (node is not JsonObject sym)
                    {
                        continue;
                    }

                    var symName = JsonRead.AsString(sym["name"]) ?? string.Empty;
                    var kind = SymbolKindName((int)(JsonRead.Int(sym["kind"]) ?? 0));
                    var container = JsonRead.AsString(sym["containerName"]);
                    var uri = JsonRead.AsString(sym["location"]?["uri"]);
                    var line = (int)(JsonRead.Int(sym["location"]?["range"]?["start"]?["line"]) ?? 0) + 1;
                    var rel = uri is not null ? RelativePath(LspClient.UriToPath(uri)) : "?";
                    var qual = string.IsNullOrEmpty(container) ? symName : $"{container}.{symName}";
                    matches.Add($"{kind} {qual}  {rel}:{line}");
                }
            }
            catch
            {
            }
        }

        return McpLines.Text(matches.Count == 0 ? $"No workspace symbols matching '{query}'." : string.Join('\n', matches));
    }

    private async Task<JsonObject> HoverAsync(JsonObject args, CancellationToken ct)
    {
        var (fullPath, line, col, err) = ResolvePosition(args);
        if (err is not null)
        {
            return McpLines.Text(err, isError: true);
        }

        var (client, fallback) = await _pool.GetForFileAsync(fullPath!, WorkspaceRoot, ct).ConfigureAwait(false);
        if (client is null)
        {
            return McpLines.Text(fallback!);
        }

        await client.EnsureSyncedAsync(fullPath!, ct).ConfigureAwait(false);
        var reqParams = TextDocPosition(fullPath!, line, col);
        var res = await RequestWithWarmupAsync(client, "textDocument/hover", reqParams, n => n is null, ct).ConfigureAwait(false);
        var text = ExtractHoverText(res?["contents"]);
        return McpLines.Text(string.IsNullOrWhiteSpace(text) ? "No hover information." : text.Trim());
    }

    private async Task<JsonObject> DiagnosticsAsync(JsonObject args, CancellationToken ct)
    {
        var file = JsonRead.AsString(args["file"]);
        if (string.IsNullOrWhiteSpace(file))
        {
            return McpLines.Text("Missing required parameter 'file'.", isError: true);
        }

        var fullPath = ResolveFilePath(file);
        if (!File.Exists(fullPath))
        {
            return McpLines.Text($"File not found: {file}", isError: true);
        }

        var (client, fallback) = await _pool.GetForFileAsync(fullPath, WorkspaceRoot, ct).ConfigureAwait(false);
        if (client is null)
        {
            return McpLines.Text(fallback!);
        }

        await client.EnsureSyncedAsync(fullPath, ct).ConfigureAwait(false);
        var uri = LspClient.PathToUri(fullPath);

        JsonArray items;
        if (client.SupportsPullDiagnostics)
        {
            var res = await client.RequestAsync("textDocument/diagnostic", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
            }, ct).ConfigureAwait(false);
            items = res?["items"] as JsonArray ?? [];
        }
        else
        {
            if (client.HasActiveProgress)
            {
                await client.WaitForProgressAsync(WarmupWait, ct).ConfigureAwait(false);
            }

            items = await client.WaitForDiagnosticsAsync(uri, PushDiagWait, ct).ConfigureAwait(false);
        }

        var severityFilter = ParseSeverityFilter(JsonRead.AsString(args["severity"]));
        var rel = RelativePath(fullPath);
        var lines = new List<string>();
        foreach (var node in items)
        {
            if (node is not JsonObject diag)
            {
                continue;
            }

            var sev = (int)(JsonRead.Int(diag["severity"]) ?? 1);
            if (severityFilter is not null && sev != severityFilter.Value)
            {
                continue;
            }

            var line = (int)(JsonRead.Int(diag["range"]?["start"]?["line"]) ?? 0) + 1;
            var col = (int)(JsonRead.Int(diag["range"]?["start"]?["character"]) ?? 0) + 1;
            var msg = (JsonRead.AsString(diag["message"]) ?? string.Empty).ReplaceLineEndings(" ").Trim();
            var source = JsonRead.AsString(diag["source"]);
            var code = diag["code"]?.ToString();
            var tag = (source, code) switch
            {
                ({ Length: > 0 }, { Length: > 0 }) => $" ({source}/{code})",
                ({ Length: > 0 }, _) => $" ({source})",
                (_, { Length: > 0 }) => $" ({code})",
                _ => string.Empty,
            };
            lines.Add($"[{SeverityName(sev)}] {rel}:{line}:{col} {msg}{tag}");
        }

        return McpLines.Text(lines.Count == 0 ? $"No diagnostics for {rel}." : string.Join('\n', lines));
    }

    private static async Task<JsonNode?> RequestWithWarmupAsync(
        LspClient client,
        string method,
        JsonObject reqParams,
        Func<JsonNode?, bool> isEmpty,
        CancellationToken ct)
    {
        var result = await client.RequestAsync(method, (JsonObject)reqParams.DeepClone(), ct).ConfigureAwait(false);
        if (isEmpty(result) && client.HasActiveProgress)
        {
            await client.WaitForProgressAsync(WarmupWait, ct).ConfigureAwait(false);
            result = await client.RequestAsync(method, (JsonObject)reqParams.DeepClone(), ct).ConfigureAwait(false);
        }

        return result;
    }

    private (string? FullPath, int Line, int Col, string? Error) ResolvePosition(JsonObject args)
    {
        var file = JsonRead.AsString(args["file"]);
        if (string.IsNullOrWhiteSpace(file))
        {
            return (null, 0, 0, "Missing required parameter 'file'.");
        }

        var lineArg = JsonRead.Int(args["line"]);
        if (lineArg is null || lineArg < 1)
        {
            return (null, 0, 0, "Parameter 'line' must be a 1-based positive integer.");
        }

        var fullPath = ResolveFilePath(file);
        if (!File.Exists(fullPath))
        {
            return (null, 0, 0, $"File not found: {file}");
        }

        var zeroLine = (int)lineArg.Value - 1;
        var symbol = JsonRead.AsString(args["symbol"]);
        var colArg = JsonRead.Int(args["column"]);

        if (!string.IsNullOrEmpty(symbol))
        {
            var lines = File.ReadAllLines(fullPath);
            if (TryFindSymbol(lines, zeroLine, symbol, out var foundLine, out var foundCol))
            {
                return (fullPath, foundLine, foundCol, null);
            }
        }

        if (colArg is >= 1)
        {
            return (fullPath, zeroLine, (int)colArg.Value - 1, null);
        }

        // Default column: first non-whitespace character on the target line.
        var fileLines = File.ReadAllLines(fullPath);
        if (zeroLine < fileLines.Length)
        {
            var text = fileLines[zeroLine];
            var idx = 0;
            while (idx < text.Length && char.IsWhiteSpace(text[idx]))
            {
                idx++;
            }

            return (fullPath, zeroLine, idx, null);
        }

        return (fullPath, zeroLine, 0, null);
    }

    /// <summary>Finds <paramref name="symbol"/> within <paramref name="zeroLine"/> ± 2 (whole-word first, then substring).</summary>
    internal static bool TryFindSymbol(string[] lines, int zeroLine, string symbol, out int foundLine, out int foundCol)
    {
        int[] offsets = [0, -1, 1, -2, 2];
        foreach (var wholeWord in new[] { true, false })
        {
            foreach (var offset in offsets)
            {
                var idx = zeroLine + offset;
                if (idx < 0 || idx >= lines.Length)
                {
                    continue;
                }

                var text = lines[idx];
                var pos = 0;
                while ((pos = text.IndexOf(symbol, pos, StringComparison.Ordinal)) >= 0)
                {
                    if (!wholeWord || IsWordBoundary(text, pos, symbol.Length))
                    {
                        foundLine = idx;
                        foundCol = pos;
                        return true;
                    }

                    pos += 1;
                }
            }
        }

        foundLine = zeroLine;
        foundCol = 0;
        return false;
    }

    private static bool IsWordBoundary(string text, int start, int length)
    {
        static bool IsIdent(char c) => char.IsLetterOrDigit(c) || c == '_';
        var leftOk = start == 0 || !IsIdent(text[start - 1]);
        var end = start + length;
        var rightOk = end >= text.Length || !IsIdent(text[end]);
        return leftOk && rightOk;
    }

    private string ResolveFilePath(string file) =>
        Path.GetFullPath(Path.IsPathRooted(file) ? file : Path.Combine(WorkspaceRoot, file));

    private string RelativePath(string fullPath)
    {
        try
        {
            var rel = Path.GetRelativePath(WorkspaceRoot, fullPath);
            return rel.Replace('\\', '/');
        }
        catch (ArgumentException)
        {
            return fullPath;
        }
    }

    private static JsonObject TextDocPosition(string fullPath, int zeroLine, int zeroCol) => new()
    {
        ["textDocument"] = new JsonObject { ["uri"] = LspClient.PathToUri(fullPath) },
        ["position"] = new JsonObject { ["line"] = zeroLine, ["character"] = zeroCol },
    };

    private static bool IsEmptyLocations(JsonNode? node) => ExtractLocations(node).Count == 0;

    private static bool IsEmptyArray(JsonNode? node) => node is not JsonArray arr || arr.Count == 0;

    private static List<(string Path, int Line, int Col)> ExtractLocations(JsonNode? node)
    {
        var list = new List<(string, int, int)>();
        void AddOne(JsonObject obj)
        {
            var uri = JsonRead.AsString(obj["uri"]) ?? JsonRead.AsString(obj["targetUri"]);
            var range = obj["range"] as JsonObject
                ?? obj["targetSelectionRange"] as JsonObject
                ?? obj["targetRange"] as JsonObject;
            if (uri is null || range?["start"] is not JsonObject start)
            {
                return;
            }

            var line = (int)(JsonRead.Int(start["line"]) ?? 0) + 1;
            var col = (int)(JsonRead.Int(start["character"]) ?? 0) + 1;
            list.Add((LspClient.UriToPath(uri), line, col));
        }

        if (node is JsonObject single)
        {
            AddOne(single);
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonObject obj)
                {
                    AddOne(obj);
                }
            }
        }

        return list;
    }

    private string FormatLocations(List<(string Path, int Line, int Col)> locs, bool includeColumn, int limit)
    {
        var fileCache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<string>();
        var totalUnique = 0;

        foreach (var (path, line, col) in locs)
        {
            var key = includeColumn ? $"{path}:{line}:{col}" : $"{path}:{line}";
            if (!seen.Add(key))
            {
                continue;
            }

            totalUnique++;
            if (output.Count >= limit)
            {
                continue;
            }

            var rel = RelativePath(path);
            var preview = ReadLinePreview(path, line, fileCache);
            var loc = includeColumn ? $"{rel}:{line}:{col}" : $"{rel}:{line}";
            output.Add(string.IsNullOrEmpty(preview) ? loc : $"{loc}  {preview}");
        }

        if (totalUnique > output.Count)
        {
            output.Add($"... (+{totalUnique - output.Count} more)");
        }

        return string.Join('\n', output);
    }

    private static string ReadLinePreview(string path, int oneBasedLine, Dictionary<string, string[]> cache)
    {
        try
        {
            if (!cache.TryGetValue(path, out var lines))
            {
                lines = File.Exists(path) ? File.ReadAllLines(path) : [];
                cache[path] = lines;
            }

            var idx = oneBasedLine - 1;
            if (idx < 0 || idx >= lines.Length)
            {
                return string.Empty;
            }

            var trimmed = lines[idx].Trim();
            return trimmed.Length > 120 ? trimmed[..120] + "…" : trimmed;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static void CollectDocumentSymbols(JsonArray symbols, int depth, List<string> output, int limit)
    {
        var indent = new string(' ', depth * 2);
        foreach (var node in symbols)
        {
            if (output.Count >= limit)
            {
                return;
            }

            if (node is not JsonObject sym)
            {
                continue;
            }

            var name = JsonRead.AsString(sym["name"]) ?? string.Empty;
            var kind = SymbolKindName((int)(JsonRead.Int(sym["kind"]) ?? 0));
            var range = sym["selectionRange"] as JsonObject ?? sym["range"] as JsonObject ?? sym["location"]?["range"] as JsonObject;
            var startLine = (int)(JsonRead.Int(range?["start"]?["line"]) ?? 0) + 1;
            var endLine = (int)(JsonRead.Int(range?["end"]?["line"]) ?? startLine - 1) + 1;
            var span = startLine == endLine ? $"{startLine}" : $"{startLine}-{endLine}";
            output.Add($"{indent}{kind} {name} ({span})");

            if (sym["children"] is JsonArray children && children.Count > 0)
            {
                CollectDocumentSymbols(children, depth + 1, output, limit);
            }
        }
    }

    private static string ExtractHoverText(JsonNode? contents)
    {
        if (contents is null)
        {
            return string.Empty;
        }

        if (contents is JsonValue val && val.TryGetValue<string>(out var str))
        {
            return str;
        }

        if (contents is JsonObject obj)
        {
            return JsonRead.AsString(obj["value"]) ?? string.Empty;
        }

        if (contents is JsonArray arr)
        {
            var sb = new StringBuilder();
            foreach (var item in arr)
            {
                var part = ExtractHoverText(item);
                if (!string.IsNullOrWhiteSpace(part))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(part.Trim());
                }
            }

            return sb.ToString();
        }

        return string.Empty;
    }

    private static int? ParseSeverityFilter(string? severity) => severity?.Trim().ToLowerInvariant() switch
    {
        "error" => 1,
        "warning" or "warn" => 2,
        "info" or "information" => 3,
        "hint" => 4,
        _ => null,
    };

    private static string SeverityName(int severity) => severity switch
    {
        1 => "error",
        2 => "warning",
        3 => "info",
        4 => "hint",
        _ => "diag",
    };

    private static string SymbolKindName(int kind) => kind switch
    {
        1 => "File",
        2 => "Module",
        3 => "Namespace",
        4 => "Package",
        5 => "Class",
        6 => "Method",
        7 => "Property",
        8 => "Field",
        9 => "Constructor",
        10 => "Enum",
        11 => "Interface",
        12 => "Function",
        13 => "Variable",
        14 => "Constant",
        22 => "EnumMember",
        23 => "Struct",
        24 => "Event",
        25 => "Operator",
        26 => "TypeParam",
        _ => "Symbol",
    };
}
