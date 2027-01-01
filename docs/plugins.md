# Plugins of the takt app

A plugin is a .NET library (a DLL) that adds work of its own to takt. takt downloads it from a source that the user
added, starts it in a process of its own, watches it and shows it in **Settings → Plugins** of the local panel. What only
one user or one team needs lives in a repository of theirs; takt gives the common mechanism.

A complete example is **Recurring tasks**, which queues tasks and starts agents of plugins by a schedule:
[`dotnet/app-plugins/RecurringTasks`](../dotnet/app-plugins/RecurringTasks). It uses only what this guide describes: a tab,
data in a file, a library in the package. To use it, add the source `github:tabacat/claude-plugins@app-plugins` in Settings →
Plugins and install it from there.

This is not the takt plugin of an agent CLI (`takt plugin install`): that one teaches Claude Code, Codex and others to
work with takt.

## Guides

- [Getting started, catalogs & lifecycle](plugins/getting-started.md) — SDK setup, `plugin.json`, `IAppPlugin`, `takt --check-plugin`, distribution catalogs (`index.json`), supervision/restart lifecycle, libraries and API versioning.
- [Queue API & critical decisions](plugins/queue-and-decisions.md) — `projects`, `tasks.read`, `tasks.create`, `events`, `notifications`, and critical rights (`plans.approve`, `paths.allow`, `merge`, `settings.security`).
- [Panel tab (`tab`)](plugins/tab.md) — custom HTML/JS tab in the local panel, `ITab` `api/` handler, `takt.js` theme/language/task-link bridge, and security limits.
- [Tools & agents (`agents.tools`, `agents`, `agents.shared`)](plugins/agents-and-tools.md) — declaring tools (methods and scripts), defining plugin agents, schemas, `before`/`after` checks, sharing agents across plugins, and user consent rules.

## Rights are a contract, not a sandbox

`plugin.json` lists the rights of a plugin. **They limit only the access to takt.** The code of a plugin is a usual
program: it runs as the user and can read files, use the network and start programs. takt does not stop that and does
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
[Queue API & critical decisions](plugins/queue-and-decisions.md#decisions-in-place-of-the-user).

`secrets` is there since the API 1.0, `agents.tools` since 1.2, the critical rights since 1.3, `agents` since 1.4,
`agents.shared` since 1.5, `cli` since 1.6 (extended in 1.7–1.8 with `cli.check_launch`, `work_folder` on `cli.models`,
and capability flags), the others since 1.1: put at least that version in `api`, or the package is refused.
