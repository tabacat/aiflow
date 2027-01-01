# App Plugins (`dotnet/`)

App plugins are out-of-process .NET DLLs (`takt plugin-host`) loaded from user-configured sources (distinct from `takt plugin` CLI harnesses). Author guide: [docs/plugins.md](../plugins.md).

## Contracts & host

- **Contracts**: `src/Aiflow.Plugin/` plus one assembly per right (`Aiflow.Plugin.Secrets`, `.Projects`, `.Tasks`, `.Tasks.Create`, `.Events`, `.Notifications`, `.Tab`, `.Agents.Tools`, `.Agents`, `.Agents.Shared`, `.Cli`, and critical rights `.Plans.Approve`, `.Paths.Allow`, `.Merge`, `.Settings.Security`). Rights restrict only Takt API access (not an OS sandbox).
- **SDK**: `src/Aiflow.Plugin.Sdk/` — reference-only NuGet package (`ref/`), published with each release.
- **Host process**: `src/Aiflow.PluginHost/` (`takt plugin-host`, `HostProcess`, `takt --check-plugin <dir>`, `PluginRights`, `PackageInspector`, `PluginConnection`).
- **Repository plugins**: `dotnet/app-plugins/` (`RecurringTasks`, `CliClaude`, `CliOpencode`, `CliCodex`, `CliQwen`, `CliCursor`, `CliAntigravity`, `CliPi`; tests in `tests/RecurringTasks.Tests`, `tests/CliPlugins.Tests`). Built against public contracts (`Contracts.props`, API 1.6–1.8), excluded from main app binary, published by CI to branch `app-plugins` (`github:tabacat/claude-plugins@app-plugins`). Versioning rules: `dotnet/app-plugins/README.md`.

## Service integration (`src/Aiflow.Service/Plugins/`)

- `AppPlugins` (state & actions), `PluginSource` (GitHub via `gh`, https, folder), `PluginCatalog`, `PluginPackages` (download/unpack/verify), `PluginStore` (`<home>/app-plugins/`), `PluginRunner` (supervision), `PluginApiCalls` (per-call right checks), `PluginAccess` (task/notification quotas & keys).
- **Critical rights (`PluginDecisions`)**: `plans.approve`, `paths.allow`, `merge`, `settings.security` — each requires explicit user consent, shares validation with panel (`TaskControl.Decisions.cs`, `ProtectedPaths`, `ProjectConfigSave`), records `by: plugin:<id>` (`Aiflow.Core/Actor`), and is re-checked by the queue pass.
- **Event journal**: `EventJournal` (`events.db`) stores numbered queue events and reconciles `TaskHistory` after every pass and at startup. External state names: `Aiflow.Core/PluginStates`.

## Tabs (`tab` right)

- `TabServer` in `Aiflow.PluginHost/Tab/` serves `tab/`, `takt.js`, `takt.css`, and routes `api/` to `ITab`. Enforces `Host: localhost:<port>`, per-start random URL token, and `Origin` for `api/`.
- Local panel only (`panel/src/sections/plugins/`, tab `plugin:<id>` in `lib/ui.svelte.ts`), rendered in an iframe (different origin from `127.0.0.1` panel, no panel cookies). Communicates via `postMessage` (`takt:ready`, `takt:look`, `takt:open-task`).

## Agent tools (`agents.tools` right)

- Manifest `tools` (`PluginTool`). Service invokes via `AppPlugins.Tools` (`PluginToolCalls`) over `ToolChannel` (max 8 concurrent calls per plugin).
- In host process, `AgentTools` dispatches to `IAgentTools` methods or `ToolScripts` (no shell, JSON on stdin, process tree killed on timeout).

## Plugin agents (`agents` & `agents.shared` rights)

- Manifest `agents`/`checks` (`PluginAgent`, `PluginAgentCheck`, `ManifestItem`).
- `PluginAgentRuns` handles launch, result reading, and readiness (`Ready`). Shares key/unfinished-task limits with `PluginTasks.QueueAsync`. Tracks both owner (manifest owner in `run.json`: tools, checks, CLI choice) and starter (`queued_by`, key, limit, result reader). User approvals and `runs_on` overrides (`set_app_plugin_agent`) live in `plugins.json`; `AgentNews` detects newly added write agents or cross-plugin tools on update.
- **Queue lifecycle**: task kind `agent` (`QueueIntake` with `IntakeCall.Run`), no PR/plan/reports: `new` → `agent_checking` → `agent_working` → `agent_checking` → `done`. Driven by `Dispatch/Dispatcher.Agent.cs`, prompts in `Prompts/Prompts.Agent.cs`, disallowed commands in `TaskStates.NotForAgent`.
- **Checks**: queue requests checks via `agent_run.check`; service runs them out-of-pass (`Service/Plugins/AgentChecks`, `IAgentChecks`, `PluginCheckCalls` → `PluginChecks`, 8 concurrent slots, waits for starting plugin and retries once on stop) and writes `agent/check.json`.
- **Session & MCP**: `Aiflow.Core/AgentAccess` (`read`/`write` capability check), `AgentRunFiles` (`.takt/<id>/agent/run.json`, `state.json`, per-session secret hash), `JsonSchemaCheck`. `LaunchSpec.Run` → `SessionRun` rebuilds permissions and MCP server `takt_run` (`takt agent-mcp`, `Service/Mcp/RunMcpServer` over dedicated pipe `takt-run-<key>` / `AgentRunChannel` → `AgentRunCalls` → `PluginToolCalls`) on every start. Result viewed locally via `/api/agent_result` (not synced to hub).

## Adding a new right

1. Add contract assembly + entry in `PluginRights.App` (with API minor) + bump `PluginApi.Current`.
2. Reference from `Aiflow.Plugin.Sdk`.
3. Add client + `--check-plugin` stub in `PluginApis` and handlers in `AppPlugins.QueueCalls` (or `PluginDecisions` for critical rights).
4. Add UI texts in `panel/src/sections/settings/plugins/texts.ts` and document in `docs/plugins.md`.
5. Cover in `tests/Aiflow.TestPlugin/`.
