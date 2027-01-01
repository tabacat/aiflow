# Queue API & critical decisions

Back to [Plugins of the takt app](../plugins.md).

## The queue of the user

Each right gives one interface: `context.Api<ITasks>()`. A failed call throws `PluginException`, a call without its right
`PluginRightException`, a call above a limit `PluginLimitException`; the text says what is wrong, in the language of takt.
States, event types and reasons are texts with constants (`TaskState`, `EventType`, `NeedsUserReason`): a newer takt can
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
  plugin; `PluginLimitException` says it. The runs of [agents](agents-and-tools.md#agents) that it starts count too, and the keys are common to both.
- The panel shows the name of the plugin at the task, in the language of takt. The line about it in the history of the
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

`Kind` says what the task is: `task`, `agent` for a run of an [agent](agents-and-tools.md#agents), and others; it is null in an event that an older
takt stored. One change can give several events. A plugin gets what happens after its install (or after the update that brought the
right), in order. takt keeps the events for 30 days; a plugin that was off longer gets `Missed`.

**`notifications`: a notification on the desktop.**

```csharp
await context.Api<INotifications>().ShowAsync(new Notification
{
    Title = "Export", Text = "The report is ready", Project = project.Id, Task = queued.Id,
}, stopping);
```

The title is `takt · <the name of the plugin>` (the name in the language of takt), yours stands before the text. A click opens the task, without `Task` the
panel. No sound; at most 5 in a minute and 30 in an hour, then `PluginLimitException`. When the user turned notifications
off, nothing is shown and the call does not fail.

In `takt --check-plugin` there are no projects, tasks and events; new tasks, notifications and decisions are only printed.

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
