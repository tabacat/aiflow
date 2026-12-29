using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;

namespace CliCodex;

/// <summary>
/// Pure-C# detached <see cref="ISessionAdapter"/> for <c>codex app-server</c> speaking JSON-RPC 2.0 over stdio.
/// </summary>
public sealed class CodexSessionAdapter : ISessionAdapter
{
    private Process? _proc;
    private StreamWriter? _stdin;
    private IAdapterSink? _sink;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _asks = new();
    private long _rpcId;
    private string _threadId = string.Empty;
    private string? _turnId;

    public async Task<AdapterOpened> OpenAsync(AdapterOpenRequest request, IAdapterSink sink, CancellationToken cancellationToken)
    {
        _sink = sink;
        var cfg = request.Config ?? [];
        var argv = (cfg["serve_argv"] as JsonArray)?.Select(n => (string?)n ?? string.Empty).Where(s => s.Length > 0).ToList()
            ?? ["codex", "app-server"];

        var psi = new ProcessStartInfo(argv[0])
        {
            WorkingDirectory = request.Cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in argv.Skip(1))
        {
            psi.ArgumentList.Add(arg);
        }

        if (request.Env is not null)
        {
            foreach (var (k, v) in request.Env)
            {
                psi.Environment[k] = v;
            }
        }

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("failed to start codex app-server");
        _stdin = _proc.StandardInput;
        _ = Task.Run(() => ReadLoopAsync(_proc.StandardOutput), CancellationToken.None);

        await RpcAsync("initialize", new JsonObject
        {
            ["clientInfo"] = new JsonObject { ["name"] = "aiflow-cli-codex", ["version"] = "1.0.0" },
        }, cancellationToken).ConfigureAwait(false);
        await NotifyAsync("initialized", []).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(request.ThreadId))
        {
            await RpcAsync("thread/resume", new JsonObject
            {
                ["threadId"] = request.ThreadId,
                ["excludeTurns"] = true,
            }, cancellationToken).ConfigureAwait(false);
            _threadId = request.ThreadId;
        }
        else
        {
            var res = await RpcAsync("thread/start", new JsonObject
            {
                ["cwd"] = request.Cwd,
                ["model"] = cfg["model"]?.DeepClone(),
            }, cancellationToken).ConfigureAwait(false);
            _threadId = (string?)res["thread"]?["id"] ?? (string?)res["threadId"]
                ?? throw new InvalidOperationException("thread/start returned no thread id");
        }

        return new AdapterOpened
        {
            ThreadId = _threadId,
            SupportsCompact = true,
            SupportsRewind = true,
        };
    }

    public async Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken)
    {
        if (request.Busy && !string.IsNullOrEmpty(_turnId))
        {
            await RpcAsync("turn/steer", new JsonObject
            {
                ["threadId"] = _threadId,
                ["turnId"] = _turnId,
                ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = request.Text }),
            }, cancellationToken).ConfigureAwait(false);
            return "sent";
        }

        var res = await RpcAsync("turn/start", new JsonObject
        {
            ["threadId"] = _threadId,
            ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = request.Text }),
        }, cancellationToken).ConfigureAwait(false);
        _turnId = (string?)res["turn"]?["id"] ?? (string?)res["turnId"];
        _sink?.TurnStarted(_turnId);
        return "sent";
    }

    public async Task InterruptAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_turnId))
        {
            await RpcAsync("turn/interrupt", new JsonObject { ["threadId"] = _threadId, ["turnId"] = _turnId }, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public Task ReplyAsync(AdapterReplyRequest request, CancellationToken cancellationToken)
    {
        if (_asks.TryRemove(request.AskId, out var tcs))
        {
            tcs.TrySetResult(new JsonObject { ["decision"] = request.Reply?.DeepClone() ?? "reject" });
        }

        return Task.CompletedTask;
    }

    public async Task<AdapterCompacted?> CompactAsync(CancellationToken cancellationToken)
    {
        await RpcAsync("thread/compact/start", new JsonObject { ["threadId"] = _threadId }, cancellationToken).ConfigureAwait(false);
        return new AdapterCompacted();
    }

    public async Task<AdapterRewound?> RewindAsync(AdapterRewindRequest request, CancellationToken cancellationToken)
    {
        await RpcAsync("thread/revert", new JsonObject { ["threadId"] = request.ThreadId, ["turnId"] = request.Ref }, cancellationToken)
            .ConfigureAwait(false);
        return new AdapterRewound { ThreadId = request.ThreadId, Rewound = true };
    }

    public Task CloseAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_proc is { HasExited: false })
            {
                _proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }

        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _proc?.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<JsonObject> RpcAsync(string method, JsonObject @params, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _rpcId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var msg = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = @params };
        await _stdin!.WriteLineAsync(msg.ToJsonString()).ConfigureAwait(false);
        await _stdin.FlushAsync(ct).ConfigureAwait(false);
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task NotifyAsync(string method, JsonObject @params)
    {
        var msg = new JsonObject { ["method"] = method, ["params"] = @params };
        await _stdin!.WriteLineAsync(msg.ToJsonString()).ConfigureAwait(false);
        await _stdin.FlushAsync().ConfigureAwait(false);
    }

    private async Task ReadLoopAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line) || JsonNode.Parse(line) is not JsonObject msg)
            {
                continue;
            }

            if (msg["method"] is JsonValue mv && mv.TryGetValue(out string? method))
            {
                var @params = msg["params"] as JsonObject ?? [];
                if (method == "turn/completed")
                {
                    var status = (string?)@params["turn"]?["status"] ?? "completed";
                    var reason = status == "interrupted" ? "interrupted" : status == "failed" ? "error" : "stop";
                    _sink?.TurnEnded(reason, (string?)@params["turn"]?["error"]?["message"]);
                }
                else if (method == "item/completed" && @params["item"] is JsonObject item)
                {
                    if ((string?)item["type"] == "agentMessage" && (string?)item["text"] is { Length: > 0 } text)
                    {
                        _sink?.Part(new JsonObject { ["kind"] = "text", ["id"] = (string?)item["id"] ?? Guid.NewGuid().ToString("N"), ["text"] = text });
                    }
                }

                continue;
            }

            if (msg["id"] is JsonValue idVal && idVal.TryGetValue(out long id) && _pending.TryRemove(id, out var tcs))
            {
                if (msg["error"] is JsonObject err)
                {
                    tcs.TrySetException(new InvalidOperationException((string?)err["message"] ?? err.ToJsonString()));
                }
                else
                {
                    tcs.TrySetResult(msg["result"] as JsonObject ?? []);
                }
            }
        }
    }
}
