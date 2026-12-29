using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;

namespace CliAntigravity;

/// <summary>
/// Pure-C# detached <see cref="ISessionAdapter"/> for Antigravity CLI speaking ACP v1 over stdio with
/// Antigravity-specific safe <c>aiflow</c> shell-segment permission auto-approval and folder-trust advice.
/// </summary>
public sealed class AntigravitySessionAdapter : ISessionAdapter
{
    private static readonly HashSet<string> SafeAiflowSubcommands = new(StringComparer.Ordinal)
    {
        "status", "report", "start-pr", "review", "review-plan", "reply", "amend", "enqueue", "after", "search",
    };

    private Process? _proc;
    private StreamWriter? _stdin;
    private IAdapterSink? _sink;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _asks = new();
    private long _rpcId;
    private string _sessionId = string.Empty;
    private bool _autoApproveAiflow;
    private string? _aiflowExe;

    public async Task<AdapterOpened> OpenAsync(AdapterOpenRequest request, IAdapterSink sink, CancellationToken cancellationToken)
    {
        _sink = sink;
        var cfg = request.Config ?? [];
        _autoApproveAiflow = (bool?)cfg["auto_approve_aiflow"] == true;
        _aiflowExe = (string?)cfg["aiflow_exe"];
        var argv = (cfg["serve_argv"] as JsonArray)?.Select(n => (string?)n ?? string.Empty).Where(s => s.Length > 0).ToList()
            ?? ["agy", "acp", "--dangerously-skip-permissions"];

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

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("failed to start agy acp");
        _stdin = _proc.StandardInput;
        _ = Task.Run(() => ReadLoopAsync(_proc.StandardOutput), CancellationToken.None);

        await RpcAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject { ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false } },
            ["clientInfo"] = new JsonObject { ["name"] = "aiflow-cli-antigravity", ["version"] = "1.0.0" },
        }, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(request.ThreadId))
        {
            try
            {
                await RpcAsync("session/resume", new JsonObject
                {
                    ["sessionId"] = request.ThreadId,
                    ["cwd"] = request.Cwd,
                    ["mcpServers"] = new JsonArray(),
                }, cancellationToken).ConfigureAwait(false);
                _sessionId = request.ThreadId;
            }
            catch (InvalidOperationException)
            {
                _sessionId = await NewSessionAsync(request.Cwd, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            _sessionId = await NewSessionAsync(request.Cwd, cancellationToken).ConfigureAwait(false);
        }

        return new AdapterOpened { ThreadId = _sessionId };
    }

    public Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken)
    {
        if (!request.Busy)
        {
            _sink?.TurnStarted();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await RpcAsync("session/prompt", new JsonObject
                {
                    ["sessionId"] = _sessionId,
                    ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = request.Text }),
                }, CancellationToken.None).ConfigureAwait(false);
                _sink?.TurnEnded("stop");
            }
            catch (Exception e)
            {
                var msg = ApplyAdvice(e.Message);
                _sink?.TurnEnded("error", msg);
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
            var choice = request.Reply?.ToString()?.Trim('"') ?? "reject";
            tcs.TrySetResult(new JsonObject
            {
                ["outcome"] = new JsonObject
                {
                    ["outcome"] = choice == "reject" ? "cancelled" : "selected",
                    ["optionId"] = choice,
                },
            });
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

    /// <summary>
    /// Evaluates whether a shell command permission request consists exclusively of safe <c>aiflow</c> invocations
    /// (no shell redirections, subshells, or non-aiflow commands).
    /// </summary>
    internal static bool IsAllowedAiflowPermission(string command, string? aiflowExe)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        if (command.Contains('`') || command.Contains("$(") || command.Contains('>') || command.Contains('<') || command.Contains('|'))
        {
            return false;
        }

        var segments = ParseSegments(command);
        if (segments.Count == 0)
        {
            return false;
        }

        foreach (var seg in segments)
        {
            if (seg.Count < 2)
            {
                return false;
            }

            var prog = seg[0].Trim('"', '\'');
            var isAiflow = string.Equals(prog, "aiflow", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prog, "aiflow.exe", StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(aiflowExe) && string.Equals(prog, aiflowExe, StringComparison.OrdinalIgnoreCase));
            if (!isAiflow || !SafeAiflowSubcommands.Contains(seg[1]))
            {
                return false;
            }
        }

        return true;
    }

    internal static List<List<string>> ParseSegments(string command)
    {
        var segments = new List<List<string>>();
        var current = new List<string>();
        var token = new StringBuilder();
        char quote = '\0';

        void FlushToken()
        {
            if (token.Length > 0)
            {
                current.Add(token.ToString());
                token.Clear();
            }
        }

        void FlushSegment()
        {
            FlushToken();
            if (current.Count > 0)
            {
                segments.Add(current);
                current = [];
            }
        }

        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    token.Append(c);
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == ';')
            {
                FlushSegment();
            }
            else if (c == '&' && i + 1 < command.Length && command[i + 1] == '&')
            {
                FlushSegment();
                i++;
            }
            else if (char.IsWhiteSpace(c))
            {
                FlushToken();
            }
            else
            {
                token.Append(c);
            }
        }

        FlushSegment();
        return segments;
    }

    internal static string ApplyAdvice(string error) =>
        error.Contains("trust", StringComparison.OrdinalIgnoreCase)
            ? $"{error}: open the workspace in Antigravity CLI and trust the folder"
            : error;

    private async Task<string> NewSessionAsync(string cwd, CancellationToken ct)
    {
        var res = await RpcAsync("session/new", new JsonObject
        {
            ["cwd"] = cwd,
            ["mcpServers"] = new JsonArray(),
        }, ct).ConfigureAwait(false);
        return (string?)res["sessionId"] ?? throw new InvalidOperationException("session/new returned no sessionId");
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
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (JsonNode.Parse(line) is not JsonObject msg)
            {
                continue;
            }

            if (msg["method"] is JsonValue mv && mv.TryGetValue(out string? method))
            {
                var @params = msg["params"] as JsonObject ?? [];
                if (method == "session/update")
                {
                    HandleUpdate(@params);
                }
                else if (method == "session/request_permission" && msg["id"] is { } reqId)
                {
                    _ = HandlePermissionAsync(reqId, @params);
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
        var kind = (string?)update?["sessionUpdate"];
        if (kind == "agent_message_chunk")
        {
            var text = (string?)update?["content"]?["text"];
            if (!string.IsNullOrEmpty(text))
            {
                _sink?.Part(new JsonObject { ["kind"] = "text", ["text"] = text });
            }
        }
    }

    private async Task HandlePermissionAsync(JsonNode reqId, JsonObject @params)
    {
        var cmd = (string?)@params["toolCall"]?["rawInput"]?["command"]
            ?? (string?)@params["toolCall"]?["rawInput"]?["CommandLine"]
            ?? string.Empty;
        if (_autoApproveAiflow && IsAllowedAiflowPermission(cmd, _aiflowExe))
        {
            var allowId = (@params["options"] as JsonArray)?
                .OfType<JsonObject>()
                .FirstOrDefault(o => (string?)o["kind"] == "allow_once")?["optionId"]?.ToString() ?? "allow_once";
            var resp = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = reqId.DeepClone(),
                ["result"] = new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = allowId } },
            };
            await _stdin!.WriteLineAsync(resp.ToJsonString()).ConfigureAwait(false);
            await _stdin.FlushAsync().ConfigureAwait(false);
            return;
        }

        var askId = $"ask-{Guid.NewGuid():N}";
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _asks[askId] = tcs;
        _sink?.Asked(new JsonObject
        {
            ["id"] = askId,
            ["kind"] = "permission",
            ["text"] = (string?)@params["toolCall"]?["title"] ?? "permission",
            ["options"] = new JsonArray("once", "always", "reject"),
        });
        var result = await tcs.Task.ConfigureAwait(false);
        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = reqId.DeepClone(), ["result"] = result };
        await _stdin!.WriteLineAsync(reply.ToJsonString()).ConfigureAwait(false);
        await _stdin.FlushAsync().ConfigureAwait(false);
    }
}
