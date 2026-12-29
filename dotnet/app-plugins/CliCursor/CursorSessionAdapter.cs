using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;

namespace CliCursor;

/// <summary>
/// Pure-C# detached <see cref="ISessionAdapter"/> for Cursor CLI speaking ACP v1 over stdio with
/// <c>cursor/ask_question</c>, <c>cursor/create_plan</c>, <c>cursor/update_todos</c> extensions and prompt-file
/// offloading above <see cref="InlinePromptLimit"/> characters.
/// </summary>
public sealed class CursorSessionAdapter : ISessionAdapter
{
    internal const int InlinePromptLimit = 6000;

    private Process? _proc;
    private StreamWriter? _stdin;
    private IAdapterSink? _sink;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode?>> _asks = new();
    private long _rpcId;
    private string _sessionId = string.Empty;
    private string? _promptDir;

    public async Task<AdapterOpened> OpenAsync(AdapterOpenRequest request, IAdapterSink sink, CancellationToken cancellationToken)
    {
        _sink = sink;
        var cfg = request.Config ?? [];
        _promptDir = (string?)cfg["prompt_dir"];
        var argv = (cfg["serve_argv"] as JsonArray)?.Select(n => (string?)n ?? string.Empty).Where(s => s.Length > 0).ToList()
            ?? ["cursor-agent", "acp"];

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

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("failed to start cursor-agent acp");
        _stdin = _proc.StandardInput;
        _ = Task.Run(() => ReadLoopAsync(_proc.StandardOutput), CancellationToken.None);

        await RpcAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject { ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false } },
            ["clientInfo"] = new JsonObject { ["name"] = "aiflow-cli-cursor", ["version"] = "1.0.0" },
        }, cancellationToken).ConfigureAwait(false);

        var res = await RpcAsync("session/new", new JsonObject
        {
            ["cwd"] = request.Cwd,
            ["mcpServers"] = new JsonArray(),
        }, cancellationToken).ConfigureAwait(false);
        _sessionId = (string?)res["sessionId"] ?? throw new InvalidOperationException("session/new returned no sessionId");

        return new AdapterOpened { ThreadId = _sessionId, MidTurn = "never" };
    }

    public Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken)
    {
        if (request.Busy)
        {
            return Task.FromResult("queued");
        }

        _sink?.TurnStarted();
        var promptText = PreparePrompt(request.Text, _promptDir);
        _ = Task.Run(async () =>
        {
            try
            {
                await RpcAsync("session/prompt", new JsonObject
                {
                    ["sessionId"] = _sessionId,
                    ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = promptText }),
                }, CancellationToken.None).ConfigureAwait(false);
                _sink?.TurnEnded("stop");
            }
            catch (Exception e)
            {
                _sink?.TurnEnded("error", e.Message);
            }
        }, CancellationToken.None);

        return Task.FromResult("sent");
    }

    public Task InterruptAsync(CancellationToken cancellationToken) =>
        NotifyAsync("session/cancel", new JsonObject { ["sessionId"] = _sessionId });

    public Task ReplyAsync(AdapterReplyRequest request, CancellationToken cancellationToken)
    {
        if (_asks.TryRemove(request.AskId, out var tcs))
        {
            tcs.TrySetResult(request.Reply?.DeepClone());
        }

        return Task.CompletedTask;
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

    internal static string PreparePrompt(string text, string? promptDir)
    {
        if (text.Length <= InlinePromptLimit || string.IsNullOrWhiteSpace(promptDir))
        {
            return text;
        }

        Directory.CreateDirectory(promptDir);
        var path = Path.Combine(promptDir, $"cursor-prompt-{Guid.NewGuid():N}.md");
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return $"Read the full instructions from {path} and follow them.";
    }

    private async Task<JsonObject> RpcAsync(string method, JsonObject @params, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _rpcId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params };
        await _stdin!.WriteLineAsync(msg.ToJsonString()).ConfigureAwait(false);
        await _stdin.FlushAsync(ct).ConfigureAwait(false);
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task NotifyAsync(string method, JsonObject @params)
    {
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = @params };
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
                var reqId = msg["id"];
                switch (method)
                {
                    case "session/update":
                        HandleUpdate(@params);
                        break;
                    case "cursor/update_todos":
                        HandleTodos(@params);
                        if (reqId is not null)
                        {
                            await SendResultAsync(reqId, new JsonObject { ["ok"] = true }).ConfigureAwait(false);
                        }

                        break;
                    case "cursor/create_plan":
                        HandleCreatePlan(@params);
                        if (reqId is not null)
                        {
                            await SendResultAsync(reqId, new JsonObject { ["ok"] = true }).ConfigureAwait(false);
                        }

                        break;
                    case "cursor/ask_question" when reqId is not null:
                        _ = HandleAskQuestionAsync(reqId, @params);
                        break;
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

    private void HandleUpdate(JsonObject @params)
    {
        var update = @params["update"] as JsonObject;
        if ((string?)update?["sessionUpdate"] == "agent_message_chunk")
        {
            var text = (string?)update?["content"]?["text"];
            if (!string.IsNullOrEmpty(text))
            {
                _sink?.Part(new JsonObject { ["kind"] = "text", ["text"] = text });
            }
        }
    }

    private void HandleTodos(JsonObject @params)
    {
        var entries = new JsonArray();
        foreach (var item in (@params["todos"] as JsonArray ?? []).OfType<JsonObject>())
        {
            entries.Add(new JsonObject
            {
                ["content"] = (string?)item["content"] ?? (string?)item["title"] ?? string.Empty,
                ["status"] = (string?)item["status"] ?? "pending",
            });
        }

        _sink?.Part(new JsonObject { ["kind"] = "plan", ["id"] = "plan", ["entries"] = entries });
    }

    private void HandleCreatePlan(JsonObject @params)
    {
        var text = (string?)@params["plan"] ?? (string?)@params["text"] ?? string.Empty;
        _sink?.Part(new JsonObject { ["kind"] = "plan", ["id"] = "plan", ["entries"] = new JsonArray(), ["text"] = text });
    }

    private async Task HandleAskQuestionAsync(JsonNode reqId, JsonObject @params)
    {
        var askId = $"ask-{Guid.NewGuid():N}";
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _asks[askId] = tcs;
        _sink?.Asked(new JsonObject
        {
            ["id"] = askId,
            ["kind"] = "question",
            ["text"] = (string?)@params["question"] ?? (string?)@params["prompt"] ?? "Question",
            ["options"] = (@params["options"] as JsonArray)?.DeepClone() ?? new JsonArray(),
        });
        var answer = await tcs.Task.ConfigureAwait(false);
        await SendResultAsync(reqId, new JsonObject { ["answer"] = answer }).ConfigureAwait(false);
    }

    private async Task SendResultAsync(JsonNode reqId, JsonObject result)
    {
        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = reqId.DeepClone(), ["result"] = result };
        await _stdin!.WriteLineAsync(reply.ToJsonString()).ConfigureAwait(false);
        await _stdin.FlushAsync().ConfigureAwait(false);
    }
}
