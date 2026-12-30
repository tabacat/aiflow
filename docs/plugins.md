# Plugins of the aiflow app

A plugin is a .NET library (a DLL) that adds work of its own to aiflow. aiflow downloads it from a source that the user
added, starts it in a process of its own, watches it and shows it in **Settings → Plugins** of the local panel. What only
one user or one team needs lives in a repository of theirs; aiflow gives the common mechanism.

A complete example is **Recurring tasks**, which queues tasks and starts agents of plugins by a schedule:
[`dotnet/app-plugins/RecurringTasks`](../dotnet/app-plugins/RecurringTasks). It uses only what this guide describes: a tab,
data in a file, a library in the package. To use it, add the source `github:tabacat/claude-plugins@app-plugins` in Settings →
Plugins and install it from there.

This is not the aiflow plugin of an agent CLI (`aiflow plugin install`): that one teaches Claude Code, Codex and others to
work with aiflow.

## Rights are a contract, not a sandbox

`plugin.json` lists the rights of a plugin. **They limit only the access to aiflow.** The code of a plugin is a usual
program: it runs as the user and can read files, use the network and start programs. aiflow does not stop that and does
not promise to. The check before an install says what the code reaches ("network", "files", "processes", "native"), as
information; a plugin can hide it. Install only what you trust.

What the rights do give: a plugin that did not declare a right cannot use that part of the API. This is checked three
times: in the package before the install, when the plugin is loaded, and by the service on each call. No right lets a
plugin change plugins: the sources, the rights and the installs belong to the user.

| Right | Contract | What it gives |
| --- | --- | --- |
| (none) | `Aiflow.Plugin` | start and stop, id, version, language, log, data folder |
| `secrets` | `Aiflow.Plugin.Secrets` | keys and passwords of the plugin in a file that only the user reads |
| `projects` | `Aiflow.Plugin.Projects` | the list of all projects |
| `tasks.read` | `Aiflow.Plugin.Tasks` | the tasks of all projects and their states |
| `tasks.create` | `Aiflow.Plugin.Tasks.Create` | new tasks in the queue |
| `events` | `Aiflow.Plugin.Events` | what happens to the tasks, also while the plugin was off |
| `notifications` | `Aiflow.Plugin.Notifications` | notifications on the desktop |
| `tab` | `Aiflow.Plugin.Tab` | a tab in the local panel with a page of the plugin |
| `agents.tools` | `Aiflow.Plugin.Agents.Tools` | tools that agents can call |
| `agents` | `Aiflow.Plugin.Agents` | agents of the plugin: it starts them and reads their results |
| `agents.shared` | `Aiflow.Plugin.Agents.Shared` | starts agents of other plugins that allow it, and reads the results |
| `cli` | `Aiflow.Plugin.Cli` | integrates an agent CLI (sessions, reviews, hooks, harnesses, limits, launch checks, model lists) |
| `plans.approve` (critical) | `Aiflow.Plugin.Plans.Approve` | approves plans |
| `paths.allow` (critical) | `Aiflow.Plugin.Paths.Allow` | gives tasks the protected paths that they ask for |
| `merge` (critical) | `Aiflow.Plugin.Merge` | sends on a pull request that stopped at the review or the merge |
| `settings.security` (critical) | `Aiflow.Plugin.Settings.Security` | changes the rules of approval, merge and protected paths |

With a critical right the plugin decides in place of the user, so each needs a consent of its own in the install window; see
[Decisions in place of the user](#decisions-in-place-of-the-user).

`secrets` is there since the API 1.0, `agents.tools` since 1.2, the critical rights since 1.3, `agents` since 1.4,
`agents.shared` since 1.5, `cli` since 1.6 (extended in 1.7–1.8 with `cli.check_launch`, `work_folder` on `cli.models`,
and capability flags), the others since 1.1: put at least that version in `api`, or the package is refused.

## From an empty project to an installed plugin

You need the .NET 10 SDK and an installed aiflow.

**1. The package with the contracts.** `Aiflow.Plugin.Sdk` is a file of each
[aiflow release](https://github.com/tabacat/claude-plugins/releases), `Aiflow.Plugin.Sdk.<version>.nupkg`. It is not on
nuget.org. Put it into a folder, for example `packages/` of your repository, and make that folder a source in
`nuget.config`:

```xml
<configuration>
  <packageSources>
    <add key="aiflow" value="packages" />
  </packageSources>
</configuration>
```

**2. The project**, `Acme.Hello.csproj`; put the version of your file:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Aiflow.Plugin.Sdk" Version="2.5.0" />
    <None Update="plugin.json" CopyToOutputDirectory="PreserveNewest" />
  </ItemGroup>
</Project>
```

The package gives the contracts only to the compiler. They are not in the output of your build and must not be in your
package: aiflow has them.

**3. The manifest**, `plugin.json`:

```json
{
  "id": "acme-hello",
  "name": "Acme Hello",
  "description": "Says hello every minute",
  "version": "1.0.0",
  "api": "1.1",
  "entry": "Acme.Hello.dll",
  "rights": ["secrets"]
}
```

| Field | Rule |
| --- | --- |
| `id` | lowercase Latin letters, digits and `-`; it never changes |
| `name` | what the user sees: a text, or a text for each language of aiflow (see below); without it the `id` |
| `description` | one or two sentences for the check before an install and the settings; the same forms; optional |
| `version` | `1.2.3`, also `1.2.3-beta.1` |
| `api` | the version of the plugin API that you use, `major.minor`; now `1.8` |
| `entry` | the DLL with your plugin, in the root of the package |
| `rights` | what you use from the table above; `[]` when nothing |
| `tools` | only with the right `agents.tools`: see [Tools for agents](#tools-for-agents) |
| `agents`, `checks` | only with the right `agents`: see [Agents](#agents) |

**Two languages.** `name` and `description` are a string, shown in every language, or an object with the languages of
aiflow, now `en` and `ru`:

```json
"name": { "en": "Ideas", "ru": "Идеи" }
```

The user sees the text in the language of aiflow, else the English one, else the one that there is, also after a change of
the language, without a new install. Each field chooses by itself. Each text becomes one line of at most 300 characters. An
empty text, a value that is not a string and another key count as absent. The `description` of a tool is not such a field:
a model reads it.

An aiflow that does not know the object shows the `id` and runs the plugin as usual.

**4. The code.** The entry DLL has exactly one public class with `IAppPlugin` and a constructor without parameters:

```csharp
using Aiflow.Plugin;
using Aiflow.Plugin.Secrets;

public sealed class Hello : IAppPlugin
{
    private Task _work = Task.CompletedTask;

    public async Task StartAsync(IPluginContext context, CancellationToken stopping)
    {
        var secrets = context.Api<ISecrets>();
        if (await secrets.GetAsync("token", stopping) is null)
        {
            context.Log.Info("there is no token yet");
        }

        _work = RunAsync(context, stopping); // the start returns, the work goes on
    }

    public async Task StopAsync(CancellationToken cancellationToken) => await _work;

    private static async Task RunAsync(IPluginContext context, CancellationToken stopping)
    {
        try
        {
            while (true)
            {
                context.Log.Info("hello");
                await Task.Delay(TimeSpan.FromMinutes(1), stopping);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
```

**5. The check**, without an install:

```
dotnet build
aiflow --check-plugin bin/Debug/net10.0
```

It checks the package, starts the plugin with an empty data folder, asks for the page of its tab if it has one, stops it and prints `plugin: ok acme-hello 1.0.0`, or
what is wrong. **This runs your code.**

**6. The install from your folder.** In Settings → Plugins add the full path of `bin/Debug/net10.0` as a source. A folder
with `plugin.json` is a source with this one plugin. Press "Install…", read the rights, agree. After the next build press
"Check for updates": aiflow compares the files, so the version may stay the same.

## The queue of the user

Each right gives one interface: `context.Api<ITasks>()`. A failed call throws `PluginException`, a call without its right
`PluginRightException`, a call above a limit `PluginLimitException`; the text says what is wrong, in the language of aiflow.
States, event types and reasons are texts with constants (`TaskState`, `EventType`, `NeedsUserReason`): a newer aiflow can
have more, so ignore what you do not know.

**`projects`: the projects.** Every other contract names a project by its `Id`.

```csharp
foreach (var project in await context.Api<IProjects>().ListAsync(stopping))
{
    context.Log.Info($"{project.Id}: {project.Name} in {project.Folder}");
}
```

**`tasks.read`: the tasks.** A list has the newest change first and at most 500 tasks; `More` says that there are others.
The text of a task comes only from `GetAsync`.

```csharp
var tasks = context.Api<ITasks>();
var open = await tasks.ListAsync(new TaskFilter { Project = project.Id, Unfinished = true }, stopping);
var first = open.Tasks.Count > 0 ? await tasks.GetAsync(project.Id, open.Tasks[0].Id, stopping) : null;
```

**`tasks.create`: a new task.**

```csharp
var queued = await context.Api<ITaskQueue>().EnqueueAsync(new NewTask
{
    Project = project.Id,
    Key = "idea-17",
    Title = "Export the report to CSV",
    Text = "The user wants the monthly report as a CSV file. Dates in ISO, a semicolon between the fields.",
}, stopping);
context.Log.Info(queued.Created ? $"queued {queued.Id}" : $"{queued.Id} is there already");
```

- It is a usual task: the plan and the merge follow the rules of the project. This right does not approve a plan and does not
  open protected paths, and no right chooses the models.
- `Key` (1 to 200 characters) is your name for the task. While the task with this key is not finished, the same key returns
  it and makes no new one, whatever the other fields say. So repeat a call that failed or that you are not sure about.
- A plugin has at most 10 unfinished tasks over all projects. The user changes the number (1 to 100) in the row of the
  plugin; `PluginLimitException` says it. The runs of [agents](#agents) that it starts count too, and the keys are common to both.
- The panel shows the name of the plugin at the task, in the language of aiflow. The line about it in the history of the
  task keeps the language of the moment when the task was queued.

**`events`: what happened.** Read, handle, confirm. What is not confirmed comes again, also after a restart, so handle an
event twice without harm.

```csharp
var events = context.Api<IEvents>();
while (true)
{
    var batch = await events.ReadAsync(cancellationToken: stopping); // waits up to 30 seconds for an event
    if (batch.Missed)
    {
        // events are lost: read the tasks themselves
    }

    foreach (var e in batch.Events.Where(e => e.Type == EventType.Finished && e.QueuedBy?.Plugin == context.Id))
    {
        context.Log.Info($"{e.QueuedBy!.Key}: {e.To}, PR {e.PullRequest}");
    }

    await events.ConfirmAsync(batch.Last, stopping);
}
```

| Type | When |
| --- | --- |
| `task.queued` | a new task |
| `task.state_changed` | another state: `From`, `To` |
| `task.needs_user` | the task waits for the user; `Reason`: `stopped`, or `plan` for a plan that the user must approve |
| `task.finished` | merged, done or cancelled: `To` says which |

`Kind` says what the task is: `task`, `agent` for a run of an [agent](#agents), and others; it is null in an event that an older
aiflow stored. One change can give several events. A plugin gets what happens after its install (or after the update that brought the
right), in order. aiflow keeps the events for 30 days; a plugin that was off longer gets `Missed`.

**`notifications`: a notification on the desktop.**

```csharp
await context.Api<INotifications>().ShowAsync(new Notification
{
    Title = "Export", Text = "The report is ready", Project = project.Id, Task = queued.Id,
}, stopping);
```

The title is `aiflow · <the name of the plugin>` (the name in the language of aiflow), yours stands before the text. A click opens the task, without `Task` the
panel. No sound; at most 5 in a minute and 30 in an hour, then `PluginLimitException`. When the user turned notifications
off, nothing is shown and the call does not fail.

In `aiflow --check-plugin` there are no projects, tasks and events; new tasks, notifications and decisions are only printed.

## Decisions in place of the user

The four critical rights let a plugin do what else only the user does. The checks are the same as for the user, a refusal is a
`PluginException` with the text that the user would see, and the history of the task and the journal name the plugin as the
author. `tasks.read` and `tasks.create` give none of these calls.

A result with `Queued = true`: a pass of the queue was running, and the next one applies the decision after it has made all
checks again. A refusal there is only a line of the journal, so read the list again when the result matters. Repeating a
decision that is applied already does no harm and writes nothing.

**`plans.approve`: plans.** The list has the plans that wait for the user. Approve only what you have looked at:
`PlanVersion` names this plan, and a plan that changed since then is refused. So are a plan with open questions and one that
lacks an addition of the user.

```csharp
var plans = context.Api<IPlanApproval>();
foreach (var plan in await plans.ListAsync(cancellationToken: stopping))
{
    if (await LooksGoodAsync(plan.PullRequest))
    {
        await plans.ApproveAsync(plan.Project, plan.Task, plan.PlanVersion, stopping);
    }
}
```

**`paths.allow`: protected paths.** Only paths that the task asks for at this moment; one other path refuses the whole call. A
task that stopped for its paths goes on when it has all of them. At another stop it gets the paths and waits on.

```csharp
var paths = context.Api<IProtectedPaths>();
foreach (var request in await paths.ListAsync(cancellationToken: stopping))
{
    var docs = request.Paths.Where(p => p.StartsWith("docs/", StringComparison.Ordinal)).ToList();
    if (docs.Count > 0)
    {
        await paths.AllowAsync(request.Project, request.Task, docs, stopping);
    }
}
```

**`merge`: on to the merge.** This is no "merge now": the task goes back to the queue, and CI, the review, the order and
"changes requested" on GitHub decide as before.

```csharp
var merge = context.Api<IMerge>();
var info = await merge.GetAsync(project.Id, task.Id, stopping);
if (info.Status == MergeStatus.Stopped && info.Stop == "ci")
{
    await merge.RequestAsync(project.Id, task.Id, info.Commit!, stopping);
}
```

| Status | Meaning |
| --- | --- |
| `stopped` | the task stopped at the review or the merge, and a request sends it on; `Stop` is the code of the stop |
| `on_its_way` | it waits for the review, is in it, or a retry is asked for already; a request changes nothing |
| `not_possible` | a request is refused; `Why` says why |

- The request names the commit that you have looked at. With another commit in the pull request it is refused.
- A stop that needs an answer, a path or a person (a question of the session, the label `needs-human`, a closed pull request)
  is `not_possible`, and so is a paused task.
- Plugins can send one task on 3 times, all of them together; then `PluginLimitException`. A retry of the user starts the count
  again.

**`settings.security`: the rules of a project.** `GetAsync` gives the values that apply and which of them the project sets
itself: `protected_paths`, `goal_keep_paths`, `goal_auto_approve`, `plan_check`, `review_identity`, `require_ci`,
`merge_wait_minutes`, `wait_workflows`, `max_rounds` and `nit_rounds`. No other setting can be changed, and not the defaults
for all projects.

```csharp
var settings = context.Api<ISecuritySettings>();
var state = await settings.GetAsync(project.Id, stopping);
await settings.ChangeAsync(project.Id, state.Version, new SecurityChanges { MaxRounds = 3 }, reset: ["nit_rounds"], stopping);
```

- A field that is null does not change; `reset` names the keys that go back to the default. One wrong value refuses the whole
  call.
- `Version` is of the values that you have read: when they changed since then, the call is refused. Read them again.
- The journal has the old and the new values.
- `SetAutoApprovalAsync(project, task, on)` turns automatic approval of one task on or off. It is in this right because it also
  approves the later plans of the task, which nobody has seen, and gives it the protected paths that it asks for.

## A tab in the panel

With the right `tab` the plugin has a tab of its own in the local panel, before "Settings", with the name from `plugin.json`
in the language of aiflow.
The page is yours: any HTML, scripts and styles from the folder `tab/` of the package. `tab/index.html` must be there.

```html
<!doctype html>
<meta charset="utf-8">
<link rel="stylesheet" href="aiflow.css">
<script src="aiflow.js"></script>
<h1>Ideas</h1>
<ul></ul>
<script>
  fetch("api/ideas").then((answer) => answer.json()).then((ideas) => {
    for (const idea of ideas) document.querySelector("ul").append(Object.assign(document.createElement("li"), { textContent: idea }));
  });
</script>
```

The plugin answers what the page asks for under `api/`:

```csharp
using Aiflow.Plugin.Tab;

context.Api<ITab>().OnRequest(async (request, cancellation) => (request.Method, request.Path) switch
{
    ("GET", "ideas") => TabResponse.Json(await LoadAsync(cancellation)),
    ("POST", "ideas") => TabResponse.Json(await AddAsync(request.Json<Idea>(), cancellation), 201),
    _ => TabResponse.NotFound(),
});
```

Register the handler in `StartAsync`. Requests can come at the same time. The files of the page need no handler; without one
every `api/` request gets 404. An exception is 500 for the page, and its text goes to the log of the plugin.

**Include the folder in the build:**

```xml
<None Update="plugin.json;tab/**" CopyToOutputDirectory="PreserveNewest" />
```

**Every address is relative** (`api/ideas`, `board.js`), never `/api/ideas`: the page is at
`http://localhost:<port>/<token>/`, and the port and the token are new at each start of the plugin. For the same reason
`localStorage` and cookies are lost with each start: keep the data in the plugin.

**`aiflow.js` is necessary.** aiflow serves it and `aiflow.css` beside your files. The script tells the panel that the page is
there; a page that has not said so in 15 seconds counts as one that does not answer. It also takes over the look of the panel:

- `lang` and `color-scheme` of the root element;
- the variables `--aiflow-bg`, `--aiflow-surface`, `--aiflow-surface-2`, `--aiflow-ink`, `--aiflow-muted`, `--aiflow-line`,
  `--aiflow-line-strong`, `--aiflow-link`, `--aiflow-ok`, `--aiflow-warn`, `--aiflow-fail`, `--aiflow-focus`, `--aiflow-font`
  and `--aiflow-mono`;
- the event `aiflow:look` of the window after each change of the theme or the language, with `detail: {scheme, language}`:
  `scheme` is `light` or `dark`, `language` is `ru` or `en`.

`aiflow.css` is optional: the body, links, buttons and fields in these colours.

**A link to a task** (since the API 1.3): `aiflow.openTask(project, task)` shows a task on the board of the panel, in the browser
and in the desktop window. The two texts are the ids that the other contracts give. When the task is gone, the panel says so. In a
page that is opened by itself, without the panel, the call does nothing.

```js
button.onclick = () => aiflow.openTask(idea.project, idea.task);
```

Limits and rules:

- Call `api/` with `fetch`, not with the submit of a form: the browser hides the origin of a form, and the request is refused.
- A body has at most 4 MB in each direction. aiflow sends nothing to the page by itself: a page that shows news asks again.
- The names `api/`, `aiflow.js` and `aiflow.css` in `tab/` belong to aiflow. Files and folders that begin with a dot are not
  served.
- The page cannot move the panel to another address; a link to another site needs `target="_blank"`.
- Only this page can call the plugin from a browser. Other programs of the user are not kept out: do not take the token for a
  password.
- The tab is only in the local panel, opened at `127.0.0.1`. The panel on the server does not have it.

`aiflow --check-plugin` also asks for the page, for `aiflow.js` and once for `api/`: 404 is a good answer there, 500 is not.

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

At most 50 tools. **`access` is a promise of yours**: aiflow gives an agent that may only read no `write` tools, but it cannot
see what a `read` tool really does. The same with `input`: the model gets the schema, and aiflow checks only that the arguments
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
console.log(`published for ${process.env.AIFLOW_PROJECT ?? "no project"}: ${text.length} characters`);
```

- `{package}` is the folder of the package. What follows it in the same argument is a path in the package, and it must exist.
- The program is a name from PATH, a path with `{package}` or a full path. No shell takes part: no `&&`, `*` or `$NAME`.
- The working folder is the data folder of the plugin. The environment has `AIFLOW_TOOL`, `AIFLOW_PLUGIN_DATA` and, when known,
  `AIFLOW_PROJECT`, `AIFLOW_PROJECT_FOLDER`, `AIFLOW_TASK`, `AIFLOW_WORK_FOLDER`, `AIFLOW_PLUGIN`, `AIFLOW_AGENT` (the last two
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
aiflow --check-plugin bin/Debug/net10.0 --tool find_idea --input input.json
```

`input.json` has the arguments; without `--input` they are `{}`. The answer is printed; an error of the tool gives the exit code 1.

## Agents

With the right `agents` (since the API 1.4) a plugin has agents of its own: instructions, tools and a form of the result, all
in the package. The plugin starts an agent with an input, aiflow runs it in an agent CLI of the user, checks the result and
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

aiflow adds how to hand over the result, the schema and what is allowed, so the instructions do not repeat that.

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
const missing = files.filter((file) => !existsSync(join(process.env.AIFLOW_WORK_FOLDER, file)));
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
  aiflow does not know is passed over. Only CLIs whose plugin declares read-only agent support (such as `claude` and `opencode`)
  can run an agent with `read`: aiflow is not sure that the others keep it from more. The user can choose another CLI, model and effort for the agent in the row of the plugin. This choice takes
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
the result, null before the work. The environment is that of a script of a tool, with `AIFLOW_CHECK`, `AIFLOW_PHASE` and
`AIFLOW_RESULT_FILE` in place of `AIFLOW_TOOL`. The agent reads the reason (up to 4000 characters): write what it has to correct.

**A method** is registered in `StartAsync`, once for each check without a script:

```csharp
context.Api<IAgents>().OnCheck("is_new", async (call, cancellation) =>
    await IsNewAsync(call.Input, cancellation) ? CheckResult.Pass() : CheckResult.Refuse("this idea has an estimate already"));
```

**A check can run twice** for the same result: when the plugin stops during it (an update, a failure), aiflow waits for the plugin
and asks again. So a check changes nothing. aiflow waits up to 10 minutes for a plugin that starts; that is not in the `timeout`.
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

`aiflow --check-plugin` checks the manifest, the files, the schemas and the registered checks, but starts no agent: `RunAsync`
prints a line, `GetAsync` gives null. For `ISharedAgents` the list is empty and `ProblemAsync` says that there is no such plugin.

## A catalog for others

A source is a folder, an https address or a GitHub repository with `index.json`:

```json
{
  "schema": 1,
  "plugins": [
    {
      "id": "acme-hello",
      "name": "Acme Hello",
      "description": "Says hello every minute",
      "versions": [
        { "version": "1.0.0", "api": "1.0", "min_aiflow": "2.5.0", "file": "packages/acme-hello-1.0.0.zip", "sha256": "…" }
      ]
    }
  ]
}
```

- `name` and `description` have the same forms as in `plugin.json`: copy them as they are.
- The package is a zip of the build output with `plugin.json` in its root (not in a folder).
- `sha256` is the hash of the zip: `sha256sum file.zip`, in PowerShell `Get-FileHash file.zip`. A package with another hash
  is not installed.
- `file`: a path from the folder of `index.json`, an https address, or in a GitHub source `release:<tag>/<file>` for a file
  of a release.
- `min_aiflow` is optional. aiflow offers the newest version that it can run and otherwise says which side to update.
- A broken entry is skipped; the reason is under the source in the settings.

| Source | Address |
| --- | --- |
| GitHub | `github:acme/plugins`, or `github:acme/plugins@branch`; read with `gh`, so a private repository works after `gh auth login` |
| Link | `https://acme.example/plugins/index.json`; only https, also after a redirect |
| Folder | a full path |

Limits: the catalog 4 MB, a package 100 MB, 300 MB unpacked. aiflow reads the sources when it starts, every 6 hours and by
the button. It never installs or updates anything by itself.

## The life of a plugin

- **Start.** 60 seconds for `StartAsync`. An exception is a failed start.
- **Watch.** aiflow asks the process every 15 seconds whether it lives; 60 seconds of silence is a failure.
- **Failure.** Restarts after 5 seconds, 30 seconds and 2 minutes, then the plugin stays stopped with the reason until the
  user presses "Start again". 30 minutes of work clear the count. A failure stops neither aiflow nor the queue.
- **Stop.** 10 seconds for `StopAsync`, then the process and what it started are killed. When aiflow itself is gone, the
  process ends within seconds.
- **Update.** An update that needs nothing new is installed at once. With a new right, or an agent that may write or use a tool of
  another plugin for the first time, it waits for the consent and the old version runs until then. A new version that does not start stays stopped: aiflow does not go back, because the data may
  be of the new version already.
- **Log.** `context.Log` and everything that the plugin writes to the console; 5 MB, the older half goes first. Do not
  write secrets there.
- **Language.** `context.Language` is the language of aiflow at the start of the plugin; it does not change while it runs.

Files, in `~/.aiflow/app-plugins/`: `plugins.json` (the sources, the installed plugins, their accepted rights and agents,
what the user chose for the agents) and for
each id `versions/`, `data/` (`context.DataFolder`), `secrets.json` and `log.txt`; `events.db` has the events of the
queue while a plugin with that right is installed. "Remove" keeps the data and the secrets
unless the user ticks the box.

## Libraries and versions

- Your libraries go into the package beside the entry DLL (the build puts them there). You can use another version of a
  library than aiflow has.
- .NET and ASP.NET Core come from aiflow. Other assemblies of aiflow are not available.
- The names `Aiflow.Plugin` and `Aiflow.Plugin.*` belong to the contracts; a package with such a file is refused.
- The API version is `major.minor`. aiflow runs a plugin with the same major and a minor that is not newer than its own.
  Within a major the contracts only grow. A plugin for 1.0 runs in every aiflow with an API 1.x.
- Each plugin that is on takes about 60–80 MB of memory.
