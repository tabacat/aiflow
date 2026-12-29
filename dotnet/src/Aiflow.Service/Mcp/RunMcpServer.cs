using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Service.Plugins;
using Aiflow.Tools.Sessions;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Mcp;

/// <summary>
/// The MCP server of a run of a plugin agent (<c>aiflow agent-mcp</c>, <see cref="SessionRun"/>), started by the agent CLI:
/// the tools of the run and <see cref="AgentRun.Submit"/>. The list comes from the files of the run, so it needs no service;
/// a call goes to the service over a connection of its own (<see cref="AgentRunChannel"/>), several at once.
/// </summary>
/// <param name="wait">How long a request looks for the service; null: 30 seconds.</param>
public sealed class RunMcpServer(string home, string root, string task, string secret, AgentRun run, JsonNode? schema, TimeSpan? wait = null)
{
    // an answer of a tool has up to 100,000 characters, and the text of the cut comes after them
    private const int MaxResultChars = 200_000;

    // beside the time of the tool: the search for the service and a little for the way. One second less than the CLI waits
    // (SessionRun.CallSeconds), so the agent reads what happened and not only that the time is over
    private static readonly TimeSpan Around = TimeSpan.FromSeconds(34);

    private readonly TimeSpan _wait = wait ?? TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _calls = new(StringComparer.Ordinal); // by the id of the request
    private readonly Lock _writing = new();

    /// <summary>The server for the variables of <see cref="SessionRun"/>.</summary>
    /// <exception cref="AiflowError">A variable is missing, or there is no such run.</exception>
    public static RunMcpServer FromEnvironment(Func<string, string?> variable)
    {
        string Need(string name)
        {
            var value = variable(name);
            if (string.IsNullOrEmpty(value) && name.StartsWith("TAKT_", StringComparison.Ordinal))
            {
                value = variable("AIFLOW_" + name["TAKT_".Length..]);
            }

            return value is { Length: > 0 } found ? found
                : throw new AiflowError(L($"нет переменной {name}: эту команду запускает сессия агента плагина", $"no variable {name}: the session of a plugin agent starts this command"));
        }
        var (home, root, task, secret) = (AiflowPaths.Home(), Need(SessionRun.RootVariable), Need(SessionRun.TaskVariable), Need(SessionRun.SecretVariable));
        var files = TaskStates.IsTaskFolder(task) ? AgentRunFiles.Of(new Store(root), task) : null;
        return files?.Run() is { } run
            ? new RunMcpServer(home, root, task, secret, run, files.Schema())
            : throw new AiflowError(L($"у задачи {task} нет запуска агента", $"the task {task} has no run of an agent"));
    }

    /// <summary>Answers until <paramref name="stdin"/> ends; nobody waits for the calls that are left then. Returns 0.</summary>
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

        McpLines.Read(stdin, message => Handle(message, Send, stop.Token), Send);
        lock (_writing)
        {
            stop.Cancel();
        }

        return 0;
    }

    /// <summary>The tools for the model.</summary>
    public JsonArray ToolList()
    {
        JsonObject Tool(string name, string description, JsonObject input) => new()
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = input,
            ["_meta"] = new JsonObject { ["anthropic/maxResultSizeChars"] = MaxResultChars },
        };
        return
        [
            .. run.Tools.Select(t => Tool(t.Name, t.Description,
                (JsonObject?)t.Input?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() })),
            Tool(AgentRun.Submit, "Submit the result of your work: Takt takes the result only from this tool, not from your messages. "
                + "An error says what is wrong: correct it and call again. A later accepted result replaces the earlier one.", SubmitInput()),
        ];
    }

    private JsonObject SubmitInput()
    {
        JsonNode? result;
        JsonNode? defs = null;
        if (run.Format != AgentRun.Json)
        {
            result = new JsonObject
            {
                ["type"] = "string",
                ["description"] = run.Format == AgentRun.Markdown ? "The whole result as Markdown." : "The whole result as plain text.",
            };
        }
        else if (schema?.DeepClone() is JsonObject own)
        {
            // `$ref` starts at the root of the schema, and that is now this object
            own.Remove("$defs", out defs);
            own.Remove("$schema");
            own.Remove("$id");
            result = own;
        }
        else
        {
            result = new JsonObject { ["description"] = "The result: a JSON value." };
        }

        var input = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["result"] = result },
            ["required"] = new JsonArray("result"),
            ["additionalProperties"] = false,
        };
        if (defs is not null)
        {
            input["$defs"] = defs;
        }

        return input;
    }

    private void Handle(JsonObject message, Action<JsonObject> send, CancellationToken stop)
    {
        var args = message["params"] as JsonObject ?? [];
        if (message["id"] is not { } id)
        {
            // the tool goes on up to its limit; only its answer is not sent
            if (JsonRead.AsString(message["method"]) == "notifications/cancelled" && args["requestId"] is { } cancelled
                && _calls.TryRemove(cancelled.ToJsonString(), out var call))
            {
                call.Cancel();
            }

            return;
        }

        switch (JsonRead.AsString(message["method"]))
        {
            case "initialize":
                _ = Task.Run(() => StartedAsync(stop), CancellationToken.None);
                send(McpLines.Result(id, new JsonObject
                {
                    ["protocolVersion"] = McpLines.Protocol(args),
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = AgentRun.Server, ["version"] = BuildInfo.Current },
                }));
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
                    var answer = McpLines.Result(id, await CallAsync(JsonRead.AsString(args["name"]) ?? string.Empty, args["arguments"], cancel.Token).ConfigureAwait(false));
                    if (_calls.TryRemove(KeyValuePair.Create(key, cancel)))
                    {
                        send(answer);
                        cancel.Dispose(); // a cancelled one is still in the hands of that message
                    }
                }, CancellationToken.None);
                break;
            default:
                send(McpLines.Error(id, -32601, $"method not found: {JsonRead.Str(message["method"])}"));
                break;
        }
    }

    // the queue finds out from it that the CLI started this server; the service can come much later
    private async Task StartedAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var (reply, _) = await AskAsync(AgentRunCalls.Request(AgentRunCalls.Started, root, task, secret), Around, stop).ConfigureAwait(false);
            if (reply is not null)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task<JsonObject> CallAsync(string name, JsonNode? arguments, CancellationToken cancel)
    {
        var limit = TimeSpan.FromSeconds(run.Tools.FirstOrDefault(t => t.Name == name)?.Timeout ?? 0) + Around;
        var (reply, error) = await AskAsync(AgentRunCalls.Request(AgentRunCalls.Call, root, task, secret, name, arguments), limit, cancel).ConfigureAwait(false);
        return reply is null ? McpLines.Text(error, isError: true)
            : McpLines.Text(JsonRead.AsString(reply["text"]) ?? string.Empty, JsonRead.Truthy(reply["error"]));
    }

    // One connection for one request. The search for the service can be repeated, a request that was sent never is: the tool may
    // have done its work.
    private async Task<(JsonObject? Reply, string Error)> AskAsync(JsonObject request, TimeSpan limit, CancellationToken cancel)
    {
        var sent = false;
        using var time = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        time.CancelAfter(limit);
        try
        {
            var pipe = new NamedPipeClientStream(".", ServiceInstance.RunPipeName(home), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await using (pipe.ConfigureAwait(false))
            {
                await pipe.ConnectAsync(_wait, time.Token).ConfigureAwait(false);
                sent = true;
                await ServiceInstance.WriteLineAsync(pipe, AiflowJson.Line(request), time.Token, ServiceInstance.MaxRunLine).ConfigureAwait(false);
                var line = await ServiceInstance.ReadLineAsync(pipe, time.Token, ServiceInstance.MaxRunLine).ConfigureAwait(false);
                return line is not null && AiflowJson.TryParse(line, out var reply) && reply is JsonObject answer ? (answer, string.Empty) : (null, Broken());
            }
        }
        catch (InvalidDataException e)
        {
            return (null, e.Message);
        }
        catch (OperationCanceledException)
        {
            return (null, sent ? L("aiflow не ответил вовремя; вызов не повторён", "aiflow did not answer in time; the call was not repeated") : Missing());
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return (null, sent ? Broken() : Missing());
        }
    }

    private static string Broken() => L("связь с aiflow прервалась во время вызова; вызов не повторён, но мог выполниться",
        "the connection to aiflow broke during the call; the call was not repeated, but it may have been done");

    private static string Missing() => L("служба aiflow не отвечает; повторите позже", "the aiflow service does not answer; try again later");
}
