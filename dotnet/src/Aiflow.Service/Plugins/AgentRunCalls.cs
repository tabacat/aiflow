using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin.Agents.Tools;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>
/// The requests of the MCP server of a run (<see cref="Mcp.RunMcpServer"/>), each checked anew against the files of the
/// run: nothing about a run is kept in memory, so a restart of the service loses none.
/// </summary>
/// <param name="roots">The roots of the registered projects; null: the registry cannot be read.</param>
public sealed class AgentRunCalls(Func<IReadOnlyList<string>?> roots, PluginToolCalls tools, TimeProvider? clock = null)
{
    /// <summary>The server of the run has started.</summary>
    public const string Started = "started";

    /// <summary>A call of a tool.</summary>
    public const string Call = "call";

    /// <summary>A request of the MCP server.</summary>
    public static JsonObject Request(string cmd, string root, string task, string secret, string? tool = null, JsonNode? arguments = null) => new()
    {
        ["cmd"] = cmd,
        ["root"] = root,
        ["task"] = task,
        ["secret"] = secret,
        ["tool"] = tool,
        ["arguments"] = arguments?.DeepClone(),
    };

    /// <summary>Does what a request asks. Every refusal and failure is an error in the answer, for the agent.</summary>
    /// <exception cref="OperationCanceledException">The service ends.</exception>
    public async Task<ToolResult> AnswerAsync(JsonObject request, CancellationToken cancellation = default)
    {
        try
        {
            var (project, store, task, files, run) = Find(request);
            if (JsonRead.AsString(request["cmd"]) == Started)
            {
                files.Change(state => state["server_at"] = Time.Iso(clock));
                return ToolResult.Ok(string.Empty);
            }

            var name = JsonRead.AsString(request["tool"]);
            if (name == AgentRun.Submit)
            {
                return Submit(files, run, request["arguments"]);
            }

            var tool = run.Tools.FirstOrDefault(t => t.Name == name)
                ?? throw new AiflowError(L($"у этого запуска нет инструмента {name}", $"this run has no tool {name}"));
            var folder = Path.Combine(store.Root, ".claude", "worktrees", task);
            return await tools.CallAsync(tool.Plugin, tool.Tool, request["arguments"], new ToolCaller(run.Plugin, run.Agent, run.Access != AgentAccess.Write),
                new ToolContext { Project = project.Id, ProjectFolder = project.Root, Task = task, WorkFolder = Directory.Exists(folder) ? folder : project.Root },
                cancellation).ConfigureAwait(false);
        }
        catch (AiflowError e)
        {
            return ToolResult.Fail(e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ToolResult.Fail(L($"aiflow не прочитал или не записал файлы запуска: {e.Message}", $"aiflow could not read or write the files of the run: {e.Message}"));
        }
    }

    private (PluginProject Project, Store Store, string Task, AgentRunFiles Files, AgentRun Run) Find(JsonObject request)
    {
        var root = JsonRead.AsString(request["root"]) ?? string.Empty;
        var key = root.Length > 0 ? PanelLinks.ProjectKey(root) : null;
        if (roots()?.FirstOrDefault(r => PanelLinks.ProjectKey(r) == key) is not { } known)
        {
            throw new AiflowError(L("этого проекта нет в aiflow", "aiflow has no such project"));
        }

        var id = JsonRead.AsString(request["task"]) ?? string.Empty;
        var store = new Store(known, clock);
        if (!TaskStates.IsTaskFolder(id) || store.Task(id) is not { } task)
        {
            throw new AiflowError(L("такой задачи нет", "there is no such task"));
        }

        var files = AgentRunFiles.Of(store, id);
        if (files.Run() is not { } run)
        {
            throw new AiflowError(L("у задачи нет запуска агента", "the task has no run of an agent"));
        }

        if (!files.Knows(JsonRead.AsString(request["secret"])))
        {
            throw new AiflowError(L("вызов не от сессии этого запуска", "the call is not from the session of this run"));
        }

        var state = JsonRead.AsString(task[TaskKeys.State]) ?? string.Empty;
        if (TaskStates.Terminal.Contains(state))
        {
            throw new AiflowError(L("задача уже закончена: инструменты закрыты", "the task is finished: its tools are closed"));
        }

        // the server says that it started only once, and a stop of the task can come before it
        return state != TaskStates.AgentWorking && JsonRead.AsString(request["cmd"]) != Started
            ? throw new AiflowError(L("агент сейчас не работает: инструменты закрыты. Закончи ход", "the agent is not at work now: its tools are closed. End your turn"))
            : (PluginProject.Of(known), store, id, files, run);
    }

    private ToolResult Submit(AgentRunFiles files, AgentRun run, JsonNode? arguments)
    {
        var (result, problem) = Read(run, run.Format == AgentRun.Json ? files.Schema() : null, arguments as JsonObject);
        return files.Change(state =>
        {
            var failed = (JsonArray)state["failed"]!;
            if (failed.Count >= run.Attempts)
            {
                return ToolResult.Fail(L("попыток больше нет: результат не принимается. Закончи работу", "no attempt is left: no result is accepted. End your work"));
            }

            if (problem is not null)
            {
                failed.Add(new JsonObject { ["at"] = Time.Iso(clock), ["kind"] = "format", ["reason"] = problem });
                var left = run.Attempts - failed.Count;
                return ToolResult.Fail(problem + "\n" + (left > 0
                    ? L($"Результат не принят. Осталось попыток: {left}", $"The result is not accepted. Attempts left: {left}")
                    : L("Результат не принят, попыток больше нет. Закончи работу", "The result is not accepted, and no attempt is left. End your work")));
            }

            state["accepted"] = files.WriteResult(run.Format, result, Time.Iso(clock));
            return ToolResult.Ok(L("Результат принят. Новый вызов заменит его", "The result is accepted. Another call replaces it"));
        });
    }

    // the bytes to keep, or what is wrong
    private static (byte[] Result, string? Problem) Read(AgentRun run, JsonNode? schema, JsonObject? arguments)
    {
        if (arguments is null || !arguments.TryGetPropertyValue("result", out var value))
        {
            return ([], L("нужен аргумент result", "the argument result is needed"));
        }

        string text;
        if (run.Format == AgentRun.Json)
        {
            if (Fit(schema, ref value) is { } wrong)
            {
                return ([], wrong);
            }

            text = AiflowJson.Indented(value, 2) + "\n";
        }
        else if (JsonRead.AsString(value) is not { } given)
        {
            return ([], L("result — текст", "result is a text"));
        }
        else if (string.IsNullOrWhiteSpace(given))
        {
            return ([], L("result пустой", "result is empty"));
        }
        else
        {
            text = given;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        return bytes.Length <= AgentRunFiles.MaxResult ? (bytes, null)
            : ([], L($"результат больше {AgentRunFiles.MaxResult / 1024 / 1024} МБ", $"the result is more than {AgentRunFiles.MaxResult / 1024 / 1024} MB"));
    }

    // what does not fit the schema. A model can give the JSON as a text: it is read when the schema does not take the text itself
    private static string? Fit(JsonNode? schema, ref JsonNode? value)
    {
        var places = schema is null ? [] : JsonSchemaCheck.Check(schema, value);
        var text = JsonRead.AsString(value);
        if (text is null || (schema is not null && places.Count == 0))
        {
            return Places(places);
        }

        if (AiflowJson.TryParse(text, out var read))
        {
            value = read;
            return Places(schema is null ? [] : JsonSchemaCheck.Check(schema, read));
        }

        return text.TrimStart() is ['{' or '[', ..]
            ? L("текст в result — не верный JSON", "the text in result is not a valid JSON")
            : Places(places);
    }

    private static string? Places(IReadOnlyList<string> places) =>
        places.Count == 0 ? null : L("результат не подходит под схему:", "the result does not fit the schema:") + string.Concat(places.Select(p => "\n- " + p));
}
