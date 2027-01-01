# Tools & agents (`agents.tools`, `agents`, `agents.shared`)

Back to [Plugins of the takt app](../plugins.md).

## Tools for agents

With the right `agents.tools` a plugin declares tools in `plugin.json`: what an agent can call to find something out or to
do something. A tool is a script of the package or a method of your DLL. The user sees the tools before the install and in
the row of the plugin, with a mark on those that change data.

The [agents](#agents) of plugins call them: your own, and with `"shared": true` those of other plugins.

```json
{
  "id": "acme-board",
  "version": "1.0.0",
  "api": "1.2",
  "entry": "Acme.Board.dll",
  "rights": ["agents.tools"],
  "tools": [
    {
      "name": "find_idea",
      "description": "Finds an idea on the board by its number. Answers with its title and text.",
      "access": "read",
      "input": {
        "type": "object",
        "properties": { "number": { "type": "integer" } },
        "required": ["number"]
      }
    },
    {
      "name": "publish",
      "description": "Publishes a text on the board and answers with its address.",
      "access": "write",
      "input": { "type": "object", "properties": { "text": { "type": "string" } }, "required": ["text"] },
      "timeout": 120,
      "script": ["node", "{package}/tools/publish.mjs"]
    }
  ]
}
```

| Field | Rule |
| --- | --- |
| `name` | 1 to 32 lowercase Latin letters, digits and `_`, a letter first; once in the plugin |
| `description` | up to 1000 characters: the model selects the tool by it, so say what it does and what it answers |
| `access` | `read`: it changes nothing; `write`: it changes something |
| `input` | a JSON Schema of the arguments with `"type": "object"`, up to 32 KB; without it the tool takes none |
| `shared` | `true`: agents of other plugins may use it too; without it only yours |
| `timeout` | seconds, 1 to 300; without it 60 |
| `script` | a list: the program and its arguments; without it the tool is a method |
| `script_windows` | the same for Windows, when it differs |

At most 50 tools. **`access` is a promise of yours**: takt gives an agent that may only read no `write` tools, but it cannot
see what a `read` tool really does. The same with `input`: the model gets the schema, and takt checks only that the arguments
are a JSON object up to 256 KB. Check them yourself.

**A method** is registered in `StartAsync`, once for each tool without a script. A declared tool without one is a failed start.

```csharp
using Aiflow.Plugin.Agents.Tools;

context.Api<IAgentTools>().OnCall("find_idea", async (call, cancellation) =>
{
    var idea = await FindAsync(call.Json<Query>()!.Number, cancellation);
    return idea is null ? ToolResult.Fail("there is no such idea") : ToolResult.Ok($"{idea.Title}\n\n{idea.Text}");
});
```

`call.Context` says for whom the call is: the project and its folder, the task, the work folder, the plugin and the agent. Each
of them can be missing. An exception is an error for the agent with its short text; the log of the plugin has the whole one.
Watch the token: when the time is over the agent has its error at once, but the call keeps its place until your method ends.

**A script** gets the arguments as JSON on stdin (UTF-8). Exit code 0: stdout is the answer. Another code: an error with the end
of stderr, or of stdout when stderr is empty.

```js
// tools/publish.mjs
import { readFileSync } from "node:fs";

const { text } = JSON.parse(readFileSync(0, "utf8"));
if (!text) {
  console.error("the text is empty");
  process.exit(1);
}
console.log(`published for ${process.env.TAKT_PROJECT ?? "no project"}: ${text.length} characters`);
```

- `{package}` is the folder of the package. What follows it in the same argument is a path in the package, and it must exist.
- The program is a name from PATH, a path with `{package}` or a full path. No shell takes part: no `&&`, `*` or `$NAME`.
- The working folder is the data folder of the plugin. The environment has `TAKT_TOOL`, `TAKT_PLUGIN_DATA` and, when known,
  `TAKT_PROJECT`, `TAKT_PROJECT_FOLDER`, `TAKT_TASK`, `TAKT_WORK_FOLDER`, `TAKT_PLUGIN`, `TAKT_AGENT` (the last two
  are those of the agent that calls).
- A script gets no secrets. A tool that needs one is a method.
- A package does not keep the "executable" mark of a file on Linux: start a shell script as `["sh", "{package}/tools/run.sh"]`.
- PowerShell needs `["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "{package}/tools/run.ps1"]`, and in the
  script `[Console]::InputEncoding` and `[Console]::OutputEncoding` set to UTF-8.
- With `script_windows` and no `script` the tool is a method on the other systems. Register it only there: a method for a tool
  with a script is refused.
- Include the folder in the build: `<None Update="plugin.json;tools/**" CopyToOutputDirectory="PreserveNewest" />`.

Limits: a tool that is not ready in its `timeout` is stopped with everything that its script started; the plugin runs on. An
answer above 100,000 characters is cut, with a mark at the end. 8 calls of one plugin run at the same time; the others wait, and
the waiting counts in their `timeout`. A call that the plugin did not finish before it stopped or crashed is an error and is not
repeated.

**Try one tool** without an install; the context is empty:

```
takt --check-plugin bin/Debug/net10.0 --tool find_idea --input input.json
```

`input.json` has the arguments; without `--input` they are `{}`. The answer is printed; an error of the tool gives the exit code 1.

## Agents

With the right `agents` (since the API 1.4) a plugin has agents of its own: instructions, tools and a form of the result, all
in the package. The plugin starts an agent with an input, takt runs it in an agent CLI of the user, checks the result and
gives it back. A run is a task of the queue: it waits for its turn, the user sees it on the board and can cancel or repeat it.
It has no plan and no pull request.

This is a whole example: an agent that reads the project and says how large an idea is. It has one tool and one check.

**The manifest**, `plugin.json`:

```json
{
  "id": "acme-ideas",
  "name": "Acme Ideas",
  "version": "1.0.0",
  "api": "1.4",
  "entry": "Acme.Ideas.dll",
  "rights": ["projects", "events", "agents.tools", "agents"],
  "tools": [
    {
      "name": "find_idea",
      "description": "Finds an idea by its number. Answers with its title and text.",
      "access": "read",
      "input": { "type": "object", "properties": { "number": { "type": "integer" } }, "required": ["number"] }
    }
  ],
  "agents": [
    {
      "name": "estimate",
      "title": { "en": "Estimate", "ru": "Оценка" },
      "description": { "en": "Reads the project and says how large an idea is", "ru": "Читает проект и говорит, насколько велика идея" },
      "instructions": "agents/estimate.md",
      "access": "read",
      "tools": ["find_idea"],
      "checks": { "after": ["files_exist"] },
      "result": { "format": "json", "schema": "agents/estimate.schema.json" },
      "runs_on": [{ "cli": "claude", "effort": "medium" }, { "cli": "opencode" }]
    }
  ],
  "checks": [
    {
      "name": "files_exist",
      "description": { "en": "The files of the estimate exist", "ru": "Файлы из оценки существуют" },
      "script": ["node", "{package}/agents/files-exist.mjs"]
    }
  ]
}
```

**The instructions**, `agents/estimate.md`:

```markdown
You estimate one idea for this project. The input is the number of the idea.

1. Get the idea with the tool `find_idea`.
2. Find the files that the idea would change.
3. Answer with the size (`small`, `medium` or `large`), these files as paths from the root of the project, and the reason in
   one or two sentences.
```

takt adds how to hand over the result, the schema and what is allowed, so the instructions do not repeat that.

**The schema of the result**, `agents/estimate.schema.json`:

```json
{
  "type": "object",
  "properties": {
    "size": { "enum": ["small", "medium", "large"] },
    "files": { "type": "array", "items": { "type": "string", "minLength": 1 }, "maxItems": 50 },
    "reason": { "type": "string", "maxLength": 500 }
  },
  "required": ["size", "files", "reason"],
  "additionalProperties": false
}
```

**The check**, `agents/files-exist.mjs`:

```js
import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";

const { result } = JSON.parse(readFileSync(0, "utf8"));
const { files } = JSON.parse(readFileSync(result, "utf8"));
const missing = files.filter((file) => !existsSync(join(process.env.TAKT_WORK_FOLDER, file)));
if (missing.length > 0) {
  console.error(`these files do not exist: ${missing.join(", ")}`);
  process.exit(1);
}
```

**The code** starts a run for the idea 17 and reads the result after `task.finished`:

```csharp
using Aiflow.Plugin;
using Aiflow.Plugin.Agents;
using Aiflow.Plugin.Agents.Tools;
using Aiflow.Plugin.Events;
using Aiflow.Plugin.Projects;

public sealed class Ideas : IAppPlugin
{
    private Task _work = Task.CompletedTask;

    public Task StartAsync(IPluginContext context, CancellationToken stopping)
    {
        context.Api<IAgentTools>().OnCall("find_idea", (call, _) =>
            Task.FromResult(ToolResult.Ok("Export the report to CSV\n\nThe user wants the monthly report as a CSV file.")));
        _work = RunAsync(context, stopping);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken) => await _work;

    private static async Task RunAsync(IPluginContext context, CancellationToken stopping)
    {
        try
        {
            var agents = context.Api<IAgents>();
            foreach (var project in (await context.Api<IProjects>().ListAsync(stopping)).Take(1))
            {
                try
                {
                    var run = await agents.RunAsync(new NewRun
                    {
                        Project = project.Id, Agent = "estimate", Key = "estimate-17", Title = "Estimate the idea 17", Input = "17",
                    }, stopping);
                    context.Log.Info($"started {run.Id}");
                }
                catch (PluginException e)
                {
                    context.Log.Info($"not started: {e.Message}"); // no CLI is ready, the limit is reached, …
                }
            }

            var events = context.Api<IEvents>();
            while (true)
            {
                var batch = await events.ReadAsync(cancellationToken: stopping);
                foreach (var e in batch.Events.Where(e => e.Type == EventType.Finished && e.QueuedBy?.Plugin == context.Id))
                {
                    if (await agents.GetAsync(e.Project, e.Task, stopping) is { State: RunState.Done } run)
                    {
                        context.Log.Info($"{run.Key}: {run.Result}");
                    }
                }

                await events.ConfirmAsync(batch.Last, stopping);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
```

Include the folder in the build: `<None Update="plugin.json;agents/**" CopyToOutputDirectory="PreserveNewest" />`.

### The fields of an agent

At most 20 agents.

| Field | Rule |
| --- | --- |
| `name` | 1 to 32 lowercase Latin letters, digits and `_`, a letter first; once in the plugin |
| `title` | what the user sees, in the forms of `name` of the plugin; without it the name |
| `description` | what the agent does, for the user, in the same forms; necessary |
| `instructions` | a `.md` file of the package, not empty, up to 64 KB |
| `access` | `read`: it reads its copy of the project and calls its tools, nothing else; `write`: it can also change files there and run programs. The copy is removed after the run: what must stay goes into the result |
| `shared` | `true` (since the API 1.5): other plugins may start it too, see [Agents of other plugins](#agents-of-other-plugins); without it only yours |
| `tools` | the tools that it may call, at most 50: an own one by its name, one of another plugin as `<plugin>/<tool>`; without it none |
| `checks` | `{ "before": […], "after": […] }`: names from `checks` of the plugin |
| `result` | `format`: `json`, `markdown` or `text`; `schema`: a file with a JSON Schema up to 32 KB, only for `json`; without it any JSON |
| `runs_on` | 1 to 10 of `{ "cli", "model", "effort" }` in the order of your choice; without `model` or `effort` the default of the CLI |
| `attempts` | how often the agent may try, 1 to 5; without it 3 |
| `timeout_minutes` | the time of one attempt, 1 to 240; without it 45 |

- **`runs_on`.** The first entry that works on this computer is taken: the CLI is on, installed and signed in. A CLI that this
  takt does not know is passed over. Only CLIs whose plugin declares read-only agent support (such as `claude` and `opencode`)
  can run an agent with `read`: takt is not sure that the others keep it from more. The user can choose another CLI, model and effort for the agent in the row of the plugin. This choice takes
  the place of the whole list, for new runs, and stays over updates; one that cannot work is a refusal, not another CLI.
- **Tools.** An own `write` tool does not fit an agent with `read`. One of another plugin must have `"shared": true`. Your plugin
  needs the right `agents.tools` only to declare tools of its own.
- **The names of tools for the model.** An own tool has its name: `find_idea`. One of another plugin has the name
  `<plugin>__<tool>`: `acme-board__publish`. Use these names in the instructions.
- **The result** has at most 1 MB.

**The schema** can have the keywords `type`, `properties`, `required`, `additionalProperties`, `items`, `minItems`, `maxItems`,
`enum`, `const`, `minLength`, `maxLength`, `pattern`, `minimum`, `maximum`, `exclusiveMinimum`, `exclusiveMaximum`, `anyOf`,
`oneOf`, `allOf` and `$ref` to `#/$defs/…`. Notes such as `title`, `description` and `format` are allowed and not checked. A
package with another keyword is refused.

### A run

- **`RunAsync`** refuses a run that could not work, with the reason, and queues nothing: the user has not agreed to the agent or
  to a tool, another plugin is off or its tool is gone, no CLI of `runs_on` is ready, or the one that the user chose is not. It can
  take some seconds.
- **`Key`** works as for `tasks.create`, and tasks and runs have their keys in common: while a task or a run with this key is not
  finished, the call returns it and starts nothing.
- **The limit** of 10 unfinished tasks counts tasks and runs together. The user changes it in the row of the plugin.
- **`Input`** has up to 100,000 characters and can be empty. **`Tools`** leaves out tools for this run: names as in the manifest;
  without it the agent has all, with an empty list none.
- **An update** of the plugin does not change a run that is queued: it keeps its instructions, schema and list of tools. Its
  calls of tools and checks go to the version that is installed then.
- **`GetAsync`** gives null for what is not a run that your plugin started. `Result` is there only in the state `done`, because before that a
  check can still refuse it. `Attempts` counts all attempts, `StopReason` says why the run waits for the user.
- With `tasks.read` and `events` a run is a task with the `Kind` `agent`.
- The user opens the result, the attempt and the last refusal from the task of the run, and sees in the statistics what each agent costs.

### Checks

A check says whether a run may start (`before`) or whether its result is good (`after`). It is a script or a method, at most 50
in a plugin.

| Field | Rule |
| --- | --- |
| `name` | as the name of an agent |
| `description` | what it checks, for the user, in the forms of `name` of the plugin; necessary |
| `timeout` | seconds, 1 to 600; without it 60 |
| `script`, `script_windows` | as for a tool; without them the check is a method |

| Outcome | When | What follows |
| --- | --- | --- |
| passed | exit code 0, `CheckResult.Pass()` | the run goes on |
| refused | another exit code: the reason is the end of stderr, or of stdout when stderr is empty; `CheckResult.Refuse("…")` | before the work: the run stops and waits for the user. After it: the agent gets the reason and tries again, while it has attempts |
| broken | the time is over, the program does not start, an exception, the installed version no longer has the check or the right `agents`, the plugin is off, stopped or removed | the run stops and waits for the user; the agent loses no attempt |

**A script** gets JSON on stdin: `check`, `phase` (`before` or `after`), `input`, `format` and `result`, the path of the file with
the result, null before the work. The environment is that of a script of a tool, with `TAKT_CHECK`, `TAKT_PHASE` and
`TAKT_RESULT_FILE` in place of `TAKT_TOOL`. The agent reads the reason (up to 4000 characters): write what it has to correct.

**A method** is registered in `StartAsync`, once for each check without a script:

```csharp
context.Api<IAgents>().OnCheck("is_new", async (call, cancellation) =>
    await IsNewAsync(call.Input, cancellation) ? CheckResult.Pass() : CheckResult.Refuse("this idea has an estimate already"));
```

**A check can run twice** for the same result: when the plugin stops during it (an update, a failure), takt waits for the plugin
and asks again. So a check changes nothing. takt waits up to 10 minutes for a plugin that starts; that is not in the `timeout`.
8 checks of one plugin run at the same time, beside its tool calls.

### Agents of other plugins

With the right `agents.shared` (since the API 1.5) a plugin starts agents that other plugins have opened with `"shared": true`. It
does not need the right `agents`; its own agents are in the list too. The contract is `ISharedAgents`:

```csharp
var agents = context.Api<ISharedAgents>();
foreach (var agent in await agents.ListAsync(stopping))
{
    context.Log.Info($"{agent.PluginName}: {agent.Title}, {agent.Access}, {agent.Problem ?? "ready"}");
}

if (await agents.ProblemAsync("acme-board", "estimate", stopping) is null)
{
    await agents.RunAsync(new NewSharedRun
    {
        Project = project,
        Plugin = "acme-board",
        Agent = "estimate",
        Key = "monday-7",
        Title = "Estimate the new ideas",
        Input = "Only those of this week.",
    }, stopping);
}
```

- **The agent stays that of its plugin**: its instructions, access, tools and checks, also the tools that are closed to others. You
  give the project, the key, the title and the input, which can be empty. You cannot change or leave out anything of the agent.
- **`ListAsync`** has the agents of every installed plugin that you may start, also of one that is off: `Problem` says why an agent
  cannot start now. **`ProblemAsync`** says it for any two names, also when the plugin or the agent is gone or closed. `RunAsync`
  refuses with the same words.
- **The run is yours**: the key, the limit of unfinished tasks and the name at the task on the board are of the plugin that started
  it. `GetAsync` gives only the runs that your plugin started: the owner of the agent does not get them from `IAgents`.
- **It is not a secret from the owner.** Its tools and checks work inside the run, and a check after the work gets the file with
  the result. The input is the text of the task: every plugin with `tasks.read` can read it.
- A run that is queued goes on when its agent is closed later. Without `shared` the next start is refused.
- **For the owner:** `shared` lets any plugin with this right start the agent, as often as its limit allows, with an input that you
  did not write. Treat the input as data in the instructions, above all when the agent has `write`.

### What the user agrees to

The install window shows each agent with its access and its tools of other plugins, and each check. An update asks again only for
what is new: an agent with `write`, one that goes from `read` to `write`, a tool of another plugin. Until the user agrees the old
version runs. An agent with a new name is a new one. A new agent with `read` and without such tools asks for nothing.
The window marks an agent that other plugins may start. An update that only sets `shared` asks for nothing: the user agreed to such
starts with the right `agents.shared` of the plugin that makes them.

`takt --check-plugin` checks the manifest, the files, the schemas and the registered checks, but starts no agent: `RunAsync`
prints a line, `GetAsync` gives null. For `ISharedAgents` the list is empty and `ProblemAsync` says that there is no such plugin.
