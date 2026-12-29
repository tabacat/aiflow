# aiflow hub

Server for aiflow nodes: ASP.NET Core (.NET 10) minimal API with SQLite storage. It lives in `dotnet/` of
`claude-plugins` next to the plugin (`plugins/aiflow/`); its history came over from the former `aiflow-server`
repository. The hub is the library `src/Aiflow.Web` (the C# namespaces are still `Aiflow.Server`); the executable
`aiflow` (`src/Aiflow`) starts it with `aiflow up --foreground --hub`. The same solution is the whole aiflow app that
the installer puts on the user's machine and that the plugin's hooks call from `PATH`. Hub milestones: settings,
database schema, `GET /healthz`, Docker image and CI (S1); user sign-in through OIDC, group policy, antiforgery and the audit log (S2); node authentication (S3); node snapshots, commands and the
user state/action API (S4); the server panel (S5); the end-to-end test with a real node (S6).

## Code

Solution `Aiflow.slnx`. A lower project never references a higher one; `Aiflow.Web` references only `Aiflow.Core`
and `Aiflow.View`. Each project has its test project `tests/<project>.Tests`. The class library `tests/Aiflow.Testing`
holds what the test projects share: `FakeClaude`, `FakeGh`, `RecordingRunner`, `TempProject`, `FixedClock`,
`RepoPaths`, `FakeServer`, and the guard that makes a test fail when it would start a real `claude`, `gh`,
`opencode` or `opencode-cli`.

| Project | Contents |
| --- | --- |
| `src/Aiflow.Core` | `Lang` (interface language, `L(ru, en)`), `LDict`, `AiflowPaths` (aiflow home, the session texts), `AppFiles` (the texts built into the app and their copies in `~/.aiflow/app/<version>/`), `BuildInfo` (the app version); `Time`, `AiflowJson` (the JSON format of the aiflow files), `JsonRead` (JSON values as text, numbers and true or false), `ExactNumbers` (rounding of the exact binary value), `TextTools` (quoting, lines, close matches), `ProcessInfo`, `ProcessRunner`, `Globs`, `AiflowError`; `TaskStates`, `Settings`, `Models`, `TaskKeys`, `TaskIntake`; `Store`, `FileLock`, `Reports`; `Events` (event routing and the seen file), `ServeFile` (`serve.json` of a task, `Alive`, `View`: the dev servers of a task, read-only), `Deps` (dependencies between tasks and projects), `Goals` (`Rounds`), `PanelLinks` with `IPanelLinks` (the panel links of the service: its URL, the link of a task, the registered protocol), `RealPath` (paths with the links followed: the same path, a path inside a folder), `Ci` (CI summaries), `Amendments`, `PlanApproval` with `IPlanGh`, `ProtectedPaths`, `HumanCodes`, `Comments` (markers, bot logins, the limit regex), `AfterMerge`, `VersionInfo` (GitHub address and commit SHA helpers; the app version is `BuildInfo`, the update info of the panel is `AppUpdate.Info` in `Aiflow.Service`); `BuildInfo.Version`, `ProcessRunner.Need`/`RepoRoot`, `Models.UnknownModelNote`; `RunProcess` (the injectable process run), `GhAccount` (the `gh` account of a project and its token), `GhRetry` (retries of `gh` after network failures), `Opencode` (which opencode, its major version, its own server), `Labels` (queue labels); `CliTools/` (`CliCatalog`: the agent CLIs aiflow knows, how to find, install and probe them; `CliToolConfig`: the `tools` key of the service file and the checks of an added CLI; `ToolUsage`: which projects and defaults chose a CLI in their `*_tool` keys) |
| `src/Aiflow.Tools` | `ClaudeEnv`, `ClaudeTrust` (whether the user trusts the folder in Claude Code; read only); `Sessions/` (the session abstraction: `IAgentCli` with `LaunchSpec`, `SessionClis` (the CLI of a role, the owner CLI of a session id, one merged session map), `HostedSessions` (the records, event logs and job folders of sessions aiflow runs itself in `<home>/sessions/hosted/`, id `<tool>-<8hex>`), `HostedCli` with `HostedSeams`, `DetachedProcess` (starts the process of a session, gives its output lines and its end to the starter, which alone writes the log), `HolderCli` (a session that the program `aiflow-holder` of `holder/` holds: the launch in the record, the copy of the program under `<home>/holder/`, the channel commands send, answer, interrupt and close) and over it `ClaudeHolderCli` (Claude Code through the Claude Agent SDK: the options of the SDK in `launch.claude`, the conversation id as a UUID in `thread_id`, the import of a background session of an older aiflow, the reviewer), `OpencodeCli` (`opencode serve` of opencode 2 or 1, the config of the session through `OPENCODE_CONFIG`) and `CodexCli` (`codex app-server` on stdio: the `thread/start` params with the sandbox, the approval policy `on-request`, the preamble as developer instructions, the typed `config` with the writable roots, the aiflow MCP server and hooks; `ReviewLaunch` for the read-only reviewer turn of `aiflow-holder once`), and, over the Agent Client Protocol, `QwenCli` (`qwen --acp`, the approval mode of the session, its settings file, `QWEN.md`) and `CursorCli` (`cursor-agent acp`, the line with the rules file, `.cursor/cli.json` merged and excluded) and `AntigravityCli` (`agy acp`, the rules before the first prompt, `.agents/hooks.json` and workspace plugin `.agents/plugins/aiflow-session/{plugin.json,mcp_config.json}` staged and excluded), `CustomSessionCli` (a CLI the user added: its run and continuation templates, the session id found by its expression, the history in the prompt file when there is no id), `HostedEvents` and `HostedEventReaders` (the readers of the event logs of each CLI, `HolderEvents` for the unified format `aiflow-events/1` of `protocol/session-events/`; the plain output of an added CLI is wrapped line by line), `HostedTurn` (one turn of `aiflow agent-host`: the event log, tokens, the end of the turn)); `IGh`/`GH` (`gh` calls, PR GraphQL batches, CI runs, labels), `PrGraphql`, `FailedTests` (the failed tests of a CI log); `Prices` (model prices and the cost of usage), `Usage` (token usage of tasks, the reviewer and the coordinator), `Transcripts` (Claude transcripts: usage, the conversation, background commands), `ApiErrors` (the usage limit and API errors at the end of a session), `OpencodeMessages` (the reviewer's conversation from opencode's database) |
| `src/Aiflow.Queue` | `Prompts` (the texts of every session: planner, worker, review, CI fix, resume, amendments, goals, the search rule, dependencies between tasks and projects, `set_after`); `MergeWorkflows` (the workflows of a merge commit); `Review`: `ReviewContext` (the state of a review run and `phase.json`), `ReviewRunner` (`gh` and opencode of the reviewer), `ReviewerProcess` (the event stream of `opencode run`), `Reviewer` (the reviewer: opencode with its config, usage records, repair and resumed sessions; any other CLI of `reviewer_tool` as one read-only run in `Reviewer.OneShot.cs`), `OneShotCommand` (the argv, stdin or prompt file of that run per CLI and for a custom template; `ReviewerTools`: the reviewer CLI is known, enabled, installed and signed in), `ReviewTexts` (markers, human comments, amendments in the brief), `PlanReview` (`aiflow review-plan`), `CiChecks` (the checks of CI, the wait, `CiWatch`, infrastructure failures, logs), `MergeHelpers` (merge, `patch_id`, `diff_lines`, the final verdict, the streak of equal outcomes), `Threads` (the bot's reviews, the code threads and their verdicts), `ReviewPublish` (findings, the review body and its comments), `ReviewRound` (`aiflow review`: one round with CI, the reviewer, the verdict and the merge); `Dispatcher` (the queue pass, sessions, reports, the planner and implementation stages, the scheduler, needs_human and the retry, discussions and questions, goals, the review queue and the review stages, the merge, PR states and lines, the GitHub outage check, the finished tasks, the worktrees and after_merge, the base branch: whether it is on origin, its CI, the CI runners, the red-branch pause and its repair), `DispatchSpawners`, `MissingTool`, `Coordinator` (the coordinator chat); `Dispatch/ServeProcesses` (the dev servers of `aiflow serve`: check, stop, spawn, and the start part `ServeProcesses.Start.cs`: `Start`, `WaitReady`, `FreePort`, `CheckName`, `JoinCommand`) |
| `src/Aiflow.View` | the statistics (`Stats`, `Daily`), the formatters (`Formats`), the panel state (`ViewState`; the sessions of a task by board step in `BoardSessions`, the pauses and the red base branch in `QueueHolds`) and the text of `aiflow status` (`Status`) |
| `src/Aiflow.Web` | one web server in two modes (see "Web server modes"): the hub (panel, `/api/*`, `/node/v2/*`, sign-in, audit, database; entry `HubHost.Run(args)`) and the local mode of the service; the action registry `ActionRegistry`; the GET routes of the local panel `Modes/LocalRoutes` (tray, daily, script log, version, the chat app preview and data) and the interface `IPanelTools` that the service implements; the panel page, the build of [`panel/`](../panel) |
| `src/Aiflow.Service` | `ServiceClient` (the client of the commands: aiflow home, the registered projects, the global config, the panel and notify tokens, `PanelAction`, `Poke`, `Forget`, `CompareVersions`); `AppUpdate` (the app releases on GitHub: check, Velopack update on Windows, the `install.sh` command on Linux); `Agentation` (the agentation source: its webhook and its event stream) and `EventAdapters` (the event sources of the service); `Mcp/` (`McpServer`, `McpTools`, `McpProjects`: the MCP server of the Claude app, run by `aiflow mcp`); the local service: `ServiceState` (lock, info, spawn, stop, ensure), `ServiceHost` (the loop, the project passes, the pipe answers, the event sink), `PanelHost` (the panel in the service), `ReleaseCheck` (a newer app release), `EventRelay` (the session monitor), `ToastTexts`/`ToastQueue`, `SessionCache`, `ServiceSeams`; the panel actions: `Actions/` (`PanelActions`: the handler table, with the handlers by subject in `PanelActions.*.cs`, for example the tool actions in `PanelActions.Tools.cs`; `UpdateActions`, `NodeActions`, `ProjectSettingsActions`, `MachineSettingsActions`, `ActionReplies`, `PanelContext`, `ActionTexts`, `RemoteState`), `CliTools/CliDetector` (the probes of the «Tools» card: PATH, version, sign-in and models, in parallel, 10 s each, kept 60 s) and `Desktop/` (`SessionTabs`, `WindowFocus`, `Opener`, `OpencodeModels`, `Launcher`); `PanelTools` (`IPanelTools` of the local panel: the MCP tools, the chat app page); the node of a hub: `Node/` (`NodeFiles`, `NodeIdentity`, `NodePairing`, `NodeHttp`, `NodeCli`, `PanelNode`: the key, `aiflow node join|status|leave`, the node in the panel) and `NodeClient` (the node threads of the service); `Desktop/` also has the desktop entries (`Autostart`, `AppProtocol`, `DesktopVerb`) and the installer parts (`InstallHooks`, `UserPath`, `LegacyCleanup`) |
| `src/Aiflow.Plugin`, `src/Aiflow.Plugin.Secrets` | the contracts of the app plugins ([docs/plugins.md](../docs/plugins.md)): the base one and one assembly for each right. Public from the first release: within a major of the API they only grow; their assembly version is that major |
| `src/Aiflow.Plugin.Sdk` | no code: the NuGet package of the contracts (`ref/` only), a file of each release |
| `app-plugins/` | the app plugins that this repository publishes ([README](app-plugins/README.md)); the app does not contain them |
| `src/Aiflow.PluginHost` | what a plugin process does (`aiflow plugin-host`, `HostProcess`), the check `aiflow --check-plugin <folder>`, the load context, the list of rights `PluginRights`, the check of a package without loading it (`PackageInspector`), the JSON channel `PluginConnection` |
| `src/Aiflow` | the executable `aiflow`: `Cli.Run` with `CliSeams`, the argument parser `Args/` (every command, its help in English only, grouped by purpose, and its usage errors); `aiflow` with no arguments is `aiflow up --open`; `--version`, `up --hub`, `review-plan --pr N`, `review --pr N`, `setup-worktree`, `after-merge`, `drop-worktree` (`WorktreeCommands`); `Commands/`: `report`, `status`, `stats`, `tick`, `after`, `approve`, `reply`, `model`, `amend`, `enqueue`, `init`, `doctor`, `gh-env`, `intake-rules` (and `status --intake-rules`), `chat`, `run`, `service`, `up`, `down`, `stop`, `ui`, `projects`, `forget` (`ServiceCommands`), `serve` (`ServeCommand`); `mcp` (`McpServer`); `Hooks/`: the hooks of Claude Code `aiflow hook search-guard` (the search guard and the write fence), `aiflow hook prompt`, `aiflow hook inbox`; a parsed command without a handler is an internal error (exit 1) |

`aiflow --version` prints the app version, which CI passes with `-p:Version=` (`.github/scripts/app-version.sh`):
- a stable release `MAJOR.MINOR.PATCH`: the previous stable tag of `AppVersionPrefix` (`Directory.Build.props`) plus
  one, or `MAJOR.MINOR.0` for a new prefix;
- a pre-release `<next stable>-<n>.g<sha7>` (for example `2.3.0-12.gabc1234`): `n` counts the commits from 1 (the
  commit of the previous stable tag, or the commit that changed the prefix, is 1) and the short commit. It sorts above the previous stable release
  and below the next one (SemVer).

A local build is `0.0.0-dev`: it never asks for an update and `aiflow doctor --hook --min-version` never warns about
it. The service writes the numeric version to `service.json`, `/api/state.version` and the node's `plugin_version`,
and the full version to `build` (`ping`, `service.json`): a pre-release service is replaced by a newer pre-release of
the same `MAJOR.MINOR.PATCH`.

The texts the sessions read are built into `Aiflow.Core` as resources: `AppFiles/prompts/*` (planner rules),
`AppFiles/templates/*` (`aiflow init`, reviewer prompts) and files linked from the plugin: `agents/*.md`, the skills
under `plugin/skills/` (`aiflow intake-rules` prints `plugin/skills/intake/SKILL.md`) and the plugin of the other
agent CLIs under `plugin/<cli>/` (from `plugins/aiflow/cli/`). `AppFiles.FilePath` writes one to
`~/.aiflow/app/<version>/` when a session needs it as a file; `PluginStage` writes the package of a CLI to
`~/.aiflow/plugins/<cli>/` for `aiflow plugin install --harness <cli>`. Nothing reads the plugin folder at run time.

### Binaries and start time

`dotnet publish src/Aiflow -c Release -r <rid>` builds a self-contained single-file ReadyToRun `aiflow` for `win-x64`,
`linux-x64` and `linux-arm64`; macOS is not built (the settings apply only with a runtime identifier; the Docker image
publishes without one and runs on the runtime of its base image). The CI job `publish` builds the three on native
runners with the version of the job `version`, runs each with `--version` and measures the start time. Windows: the
Velopack package (`vpk pack`, pack id `aiflow`, no Velopack shortcuts): `aiflow-<version>-win-x64-Setup.exe` (renamed after `vpk pack`), the full `.nupkg`
and the update feed. Linux: `aiflow-<rid>.tar.gz` with the binary alone at its root (with the exec bit). The jobs
`install-linux` and `install-windows` install them (`install.sh` from a local copy of the release; `Setup.exe
--silent`), check what the install leaves (PATH, the `Run` value, `aiflow://`, the Start menu item) and, on Windows,
uninstall and check that it is gone and `~/.aiflow` stays.

The job `upload-release` puts all of it and `Aiflow.Plugin.Sdk.<version>.nupkg` with [`install.sh`](install.sh) and `SHA256SUMS` (`sha256sum` format) into a
draft release, which users do not see, while the checks and the install tests still run. The job `release` makes the
draft public after every check of the workflow is green; when one is red, the draft stays a draft. A published
pre-release deletes the left-over pre-release drafts of older commits (its ancestors); the draft of a newer commit and
the draft of a stable version stay (the rules are in `.github/scripts/publish-release.sh`). Every file gets a build
attestation of GitHub (keyless, the identity of the workflow run); check a downloaded file with
`gh attestation verify <file> --repo tabacat/claude-plugins`. The files have no Authenticode signature.
- a push to `master`: the one GitHub pre-release with the version as its tag and title (`<next stable>-<n>.g<sha7>`, so
  it is listed with the versions on the releases page); it replaces every previous pre-release (deleted with its tag
  after the new one is published), is never marked latest, and an older build never replaces the pre-release of a newer
  commit. `install.sh` finds its
  tag through the GitHub API; take the script itself from `master`:
  `curl -fsSL https://raw.githubusercontent.com/tabacat/claude-plugins/master/dotnet/install.sh | AIFLOW_CHANNEL=prerelease sh`;
- a manual run of the workflow `dotnet` on `master` with `stable`: the release `<version>` (tag and title; `app-v<version>`
  before 2.0), marked latest (`releases/latest/download/`), then the hub image `<version>` and `latest`
  (`hub-image.yml`; a push to `master` tags only `edge` and the commit).

It also deletes the `build-*` releases of the earlier delivery. The update channel (`update_channel` in
`~/.aiflow/config.json`: `stable` by default or `prerelease`; `aiflow update --channel`, the panel's general settings)
decides what the app offers: `stable` only the latest stable release, `prerelease` also the pre-release (Velopack
`GithubSource` with pre-releases; Linux: `AIFLOW_CHANNEL=prerelease` for `install.sh`). Back on `stable`, a
pre-release install waits for the next stable release (no downgrade).

The Windows installer runs the install hook of the app (`VelopackApp` in `Program.cs`, `Desktop/InstallHooks`): the
user PATH gets `%LocalAppData%\aiflow\current`, then the `Run` value `aiflow`, `HKCU\Software\Classes\aiflow`, the
Start menu item `Programs\aiflow\aiflow.lnk` (`aiflow desktop open` through `conhost --headless`), the cleanup of the
old delivery (`Desktop/LegacyCleanup`, also at every service start) and the service start. The uninstall hook takes
all of it back; `~/.aiflow` stays. Updates: `aiflow update [--check]`, the panel actions `check_update`/`update_app`
and the 6-hour check of the service, never silent.

The hooks call the binary as `aiflow hook search-guard`, `aiflow hook prompt` and `aiflow hook inbox`
(`src/Aiflow/Hooks`). Each exits before it reads any project when it has nothing to do: `search-guard` and `inbox`
when `guard/` or `inbox/` of the aiflow home is empty, `prompt` when the state folder does not exist.

Start time of `aiflow --version` (median of 20 runs after 2 warm-up runs):

| Platform | `aiflow --version` |
| --- | --- |
| Windows 11, x64 (local machine) | 28 ms |
| Linux x64 (Docker on the same machine) | 16 ms |
| Windows x64 (CI `windows-latest`) | 85 ms |
| Linux x64 (CI `ubuntu-latest`) | 37 ms |
| Linux arm64 (CI `ubuntu-24.04-arm`) | 32 ms |

The CI numbers come from the job `publish` (its step summary has them for every run); shared runners vary from run
to run.

Time of a hook call that has nothing to do (an empty aiflow home; the input is piped through `bash`, median of 20
runs after 2 warm-up runs, Windows 11 x64, a busy local machine where `aiflow --version` took 73 ms in the same
measure): `aiflow hook search-guard` 65 ms, `aiflow hook prompt` 87 ms, `aiflow hook inbox` 91 ms. A hook costs about
one start of the binary.

## Web server modes

`WebHost.Build(builder, mode)` builds the one web server of `Aiflow.Web`. A mode has three parts: the sign-in mode
(`AuthMode`), the project sources (every `IProjectSource` in DI; `GET /api/state` lists their projects in the order
of registration) and the action target (`IActionTarget`, one per mode; `POST /api/action` and `GET /api/settings`
only read the request and call it).

- Hub (`AuthMode.Oidc`, `HubHost.Run`): OIDC, cookies, antiforgery, the database, `/node/v2/*`; the projects come
  from the node snapshots (`NodeProjects`), the actions become node commands (`NodeCommands`). Everything below.
- Local (`AuthMode.Local(token, port)`, for the local service): Kestrel listens on
  `127.0.0.1:<port>` only. A request whose `Host` (without the port) is not `127.0.0.1` or `localhost` gets `403`
  (`{"error":"forbidden"}` on `/api/*`, the text `forbidden` elsewhere); a `POST` without the header `X-Aiflow-Token`
  equal to the token of the service gets `403 {"error":"forbidden"}`. Every other request needs the sign-in cookie or
  that header (`PanelSignIn`): without them a page (`/`, `/terminal/{id}`) answers `401` with the sign-in page, the
  rest `403`; the static files, the PWA files and `/signin` are public. `/signin?code=…` takes a one-time code (5
  minutes, one use, signed with the token and bound to the port) and sets the cookie. `GET /` is the panel page in `local`
  mode with the token, the language of this machine (`AIFLOW_LANG`, else `lang` of `~/.aiflow/config.json`) and the CSP
  with `worker-src 'self'`. No accounts, database, health check, rate limits or node routes: they answer `404`. The
  body of `/api/action` has no 64 KB cap; bad JSON is `400 {"error": "<parser message>"}`. The projects come from
  their folders (`LocalProjects`, the panel state of `Aiflow.View`), the actions run in-process (`LocalActions`:
  errors are `{"error": "<text>"}` in the language of the machine; the handlers are `PanelActions` of
  `Aiflow.Service`, every action of the registry). `GET /api/state` of the local mode has `node` (between `now` and
  `projects`): the link of this machine to a hub from `IPanelNode`, or `null`; the hub state has no such key. A call that does not come from the panel (`origin` is not `panel`, a node relay) gets fixed
  codes: `400 bad_command` (not an object, unknown action), `403 local_only` (an action the hub may not send),
  `404 unknown_project` (unknown, not initialized or `remote: false` in its config), the same for `tick`.
  `open_session`, `open_orchestrator` and `open_reviewer` open a terminal tab (Windows Terminal window `aiflow`, else
  `cmd`; Terminal on macOS; `x-terminal-emulator`, `gnome-terminal`, `konsole` or `xterm` on Linux); `open_url` opens only
  `http`/`https` links; `open_folder` opens the project root in the file manager; `open_attached_folder` (`value`: a
  path) opens only a folder from the project's `folders` that is on disk.
  Attached folders (`folders` of `.aiflow/config.json`, `AttachedFolders` in `Aiflow.Core`): folders outside the
  repository with `path`, `label`, `description`, `access` (`read`/`write`) and `roles` (`planner`, `worker`,
  `reviewer`). A launch of such a role gets a prompt block and `--add-dir` for each folder on disk (a missing one is
  `folder_missing` in the task log); `write` folders are extra roots of the write fence; the opencode reviewer gets the
  block, `external_directory` permission and the mark "changed after the plan" (against `folder_times` recorded at the
  planner launch). `/api/state` has `projects[].folders` with `status`, `files`, `files_capped`, `modified`; the remote
  snapshot drops their paths.
  `GET /api/live?token=` is the one WebSocket of the page (`LiveRoutes`): the state of `/api/state`, first whole and then
  only what changed, and the new events of each open chat. The state is built once for all pages, on a change of the
  queue, when a page asks and every 5 s. The service panel (`AuthMode.Local(token, port)`, `service: true` in `/api/state`) also has
  `POST /api/notify` (and its `OPTIONS` preflight, CORS `*`): the notify token in `X-Aiflow-Token` or `?token=`
  (else `403`), one event or a list, the query fields added to each; the panel token is not accepted there. The
  one-project panel of `aiflow ui` passes `service: false`: no `/api/notify`. The service runs the panel in its own
  process (`PanelHost`, `127.0.0.1:<ui_port>`); a busy port leaves the service without a panel, `panel_error` in
  `service.json` says why, and it tries again every 30 s. A changed `ui_port` (`set_ui_port`, or the file) moves the
  panel to the new port on the next pass, without a restart; `0` closes it.

Settings are layered: built-in defaults ← the service file `~/.aiflow/config.json` (project options that are not
project-only; dicts merge one level deep) ← the project's `.aiflow/config.json`. A missing or damaged service file
gives built-in ← project. `ui_port` and `tick_seconds` are service settings only; the same keys in a project file are
ignored. Every write to the service file holds `config.lock`. The panel edits the defaults with `get_default_config` /
`set_default_config` and the service settings with `set_ui_port` (answers `{ui_port, url}`) and `set_tick_seconds`;
none of the four goes through the hub.

The registry of the panel actions (`ActionRegistry`, 95 names) says for each
whether the hub may send it to a node (`RemoteOk`) and what it needs locally (nothing, a known project, an initialized
project).

## Node protocol v2

The contract is [`protocol/`](protocol). The test project links it by a relative path; tests validate every example
and every server response against the schemas.

The panel page is the build of [`panel/`](../panel) (Svelte); its PWA files `icon-192.png`, `icon-512.png`,
`icon-maskable-512.png` (without transparent corners: a phone cuts its own shape out of it) and `manifest.{ru,en}.webmanifest` are in [`src/Aiflow.Web/Panel/web/`](src/Aiflow.Web/Panel/web). The build of `Aiflow.Web`
embeds both (`Panel.targets`, see "Build and test").

## Panel

`GET /` serves the page in `server` mode to a signed-in user of the allowed group (others: OIDC redirect or `403`).
The server replaces `__AIFLOW_MODE__`, `__AIFLOW_TOKEN__` (antiforgery request token), `__AIFLOW_LANG__`
(`Aiflow__Lang`) and `__AIFLOW_NONCE__` (16 random bytes per request, base64) and sends a strict
`Content-Security-Policy` with the same nonce (`script-src 'nonce-…'`, `frame-ancestors 'none'`). The start fails
if the page lacks one of the placeholders or refers to a file that is not embedded. `/manifest.webmanifest`
(language of `Aiflow__Lang`), `/icon-192.png`, `/icon-512.png` and `/icon-maskable-512.png` are anonymous, and so are `GET /assets/{file}` (the scripts, styles and fonts of the page; the names have
a content hash, so they are cached for a year) and `GET /licenses/{file}` (the licences of what the page contains); any
other name is `404`. Every response carries `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`
and `X-Frame-Options: DENY`.

### Notifications

The panel can send notifications to a browser (Web Push), also while it is closed: Settings → "Notifications on this
device". It is made for the panel installed on an Android phone. Each device chooses its groups of events and its projects.

- `GET /sw.js` is the service worker (`src/Aiflow.Web/Push/sw.js` with the texts of the server language), anonymous and
  `no-cache`. It only shows notifications and does what a press on them says: it has no `fetch` handler, so the page always
  comes from the server.
- A plan that can be approved has the button "Approve plan", and a task that needs the user has "Retry". A press works while
  the panel is closed: the worker takes the sign-in of the device, sends `POST /api/action`, and the notification shows the
  result. The button is about one plan or one stop (`plan_at` and `stop_at` of the task row, sent as `value`): the node refuses
  it when the task has another one. A node of an older version sends neither, so its notifications have no buttons. No link
  performs an action.
- When a task no longer waits for the user, or is closed, its notification changes once and without a sound to "No longer
  needed", 30 seconds later. Only a device that shows the notification gets it: the server keeps what each one shows (table
  `PushShown`, 30 days), and the worker tells it when the user presses or removes one. A push never takes a notification away:
  a browser shows its own in place of a push that shows nothing.
- The server finds the new events in the snapshots of the nodes. An event is sent once. An event
  older than 15 minutes is sent only while its task still waits for the user, so a computer that connects again repeats nothing.
- The server needs outbound https to the push services of `Aiflow__PushHosts`: `fcm.googleapis.com` for Chrome and
  `updates.push.services.mozilla.com` for Firefox by default. When a browser uses another one, turning on fails and the
  message names the host: add it to the setting.
- The messages are encrypted for the browser (RFC 8291); a push service sees only the size and the time. The server signs with
  the key `<DataDir>/push-vapid-key.pem`, made at the first start and readable by its owner only. The rules of the server
  key apply: a file that cannot be read stops the start. With a new key each device must turn notifications on again.
- A push service that does not answer is asked again for 24 hours. The address of a device is a secret: it is in no log and
  no audit entry.
- When the sign-in of a device ends (30 days), it gets one last notification, "sign in again". After the sign-in it goes on
  with its settings. A log out removes it, and so do 60 days without an open page.

The node protocol is v2; [`protocol/README.md`](protocol/README.md) has the messages, the signatures and the test vectors.
Every node request carries `X-Aiflow-Protocol: 2`; without it, or with another version, and on every path under
`/node/v1/` the server answers `426 {"error":"unsupported_protocol","message","supported":[2]}`. Errors are
`{"error","message"}`.

| Endpoint | Protection | Answers |
| --- | --- | --- |
| `POST /node/v2/pair` | the one-time code (MACs in both directions) and the signature of the node | `200` with the public key of the server; `403` with the reason |
| `POST /node/v2/session` | signatures of both sides | `200` with a session of one hour; `403 revoked`, `404 unknown_node`, signed by the server |
| `PUT /node/v2/state` | sealed (AES-256-GCM) | `200 {"ok":true}` (also when `seq` is not newer: ignored); `400 bad_request`, `413 too_large` |
| `POST /node/v2/commands/poll` `{"wait"}` | sealed | `200 {"commands": [...]}` at once when there are commands, else with an empty list after the wait |
| `POST /node/v2/commands/{id}/result` `{"ok", "data", "error"}` | sealed | `200 {"ok":true}`; `404 not_found` for an unknown id or a command of another node |
| `GET /node/v2/live` | sealed (a header in place of the body, and every message) | a WebSocket for the chats; `400 upgrade_required` without an upgrade |
| `POST /node/v2/files/{id}` | sealed, an empty body | the bytes of a file of a message, sealed; `404 not_found` for no such file or one of another node |
| `POST /node/v2/files/{id}/taken` | sealed, an empty body | `200 {"ok":true}`: the node has saved the file, and the server deletes it |

- Connecting a computer: a signed-in user makes a code in the panel (Nodes → "Connect a computer") and enters it on the
  computer. There is no separate approval. The code works once, for 10 minutes; it is only in the memory of the server
  and in no log or audit entry, so a restart of the server forgets it.
- Keys are ECDSA P-256. `node_id` is base64url (no padding) of SHA-256 over the SPKI DER of the key of the node.
- The key of the server is the file `<DataDir>/node-server-key.pem`, made at the first start and readable by its owner only.
  Every connected computer accepts only this key: **back it up with the database**. Without the file the server makes a new
  one and every computer has to be connected again; an unreadable file stops the start.
- Without `Aiflow__PublicOrigin` pairing and sessions answer `503 not_configured`.
- Sessions are in memory. After a restart the nodes make new ones by themselves; revoking a node ends its sessions at
  once. The user cookie is ignored on `/node/`.
- Rate limits (fixed window of one minute, `429 rate_limited` with `Retry-After`): per client IP — pair 10, session 20;
  per `node_id` and client IP together — pair 5, session 6.
- Audit actions: `node.pairing_created`, `node.pair` (with the user who made the code), `node.revoke`, `node.rename`,
  `node.auth_failed`, `node.rate_limited` (once per limit, node, client IP and window).
- Every accepted node request updates the node's `last_seen` (at most once per 10 s).
- Upgrade from protocol v1: update the server first, then the app on each computer, then connect each computer again. The
  computers of v1 are listed with the status `outdated` and show no projects until then; requests that waited for an approval
  are deleted.

### Snapshots

`PUT /node/v2/state` takes a JSON object, plain or gzip inside the sealed body; it is capped at 10 MB
before and after decompression. `seq` is an integer ≥ 0, `projects` an array of objects whose `key` matches
`^[A-Za-z0-9_-]{1,64}$`. The server keeps one snapshot per node, as sent, and replaces it only with a greater
`seq`; `plugin_version`, when present, updates the node.

### Commands

`POST /node/v2/commands/poll` waits up to `wait` seconds (at most 30) and wakes
at once when a user issues a command for the node. One answer has at most 20 commands, oldest first:

```json
{"commands": [{"id": "<uuid>", "project": "<project_key>", "action": "approve", "task": "<task id or null>",
  "value": null, "later": false, "created_at": "...Z", "expires_at": "...Z", "issued_by": "<user>"}]}
```

- Life cycle: `queued` → `delivered` → `done` | `failed` | `expired`. A delivered command without a result is
  delivered again with the same `id` after 2 minutes; a command lives 10 minutes, then it is `expired` and never
  delivered.
- The node answers `POST /node/v2/commands/{id}/result` (body ≤ 1 MB): `ok: true` → `done`, `ok: false` →
  `failed` (`error: "expired"` → `expired`). The first result wins; a result for an expired command is only
  written to the audit log. The node cleans the result (`data` and `error`) directly before it sends it, with the
  rules of the snapshot: the folders of its projects become `<project>`, the home folder `~`, tokens and commands of
  the machine are left out.
- `task`, when given, is one task folder name; another value gets `bad_command` from the node.
- Commands live in memory signals of one process: run one server instance.
- The cleanup service expires overdue commands and deletes final commands older than 7 days.
- The commands of a chat (`session_*`) carry the text of the user: their `value` is erased when they are final, and they are
  deleted 15 minutes after they were created (at the next cleanup). Neither their results nor the audit log have the text.
- `open_session`, `open_reviewer` and `open_orchestrator` open only a chat; what needs a terminal is refused on the node.

### Chats

The page of the hub shows the chats of the sessions as the local panel does, without terminals. The code is
`src/Aiflow.Web/Chats`; the hub keeps no text of a chat, only the open subscriptions in memory and, for minutes, the
files of messages on their way to a computer.

- The node opens one socket, `GET /node/v2/live`, and keeps it. Its messages are in
  [`protocol/README.md`](protocol/README.md#chats).
- A page opens one socket, `GET /api/live`, with its first chat: a signed-in user, and an `Origin` of this server
  (`Aiflow__PublicOrigin`, or the host of the request). The page sends `chat {sub, project, sid, after}` and
  `chat_end {sub}`, with `project` = `<node_id>/<key>`. The hub sends `events {sub, events}`, `session {sub, status}`,
  `gone {sub}` (no such session, or not of this project), `offline {sub}` (the node has no socket; the chat goes on by
  itself when it has) and `closed {sub, reason}` (`off`: switched off on that computer, `revoked`, `limit`: more than 20
  chats on one page). The board itself stays a poll of `/api/state`.
- `GET /api/session/{sid}/history?project=<node_id>/<key>` answers `{sid, status, events}`: `404 unknown_session`,
  `503 node_offline` or `chats_off`, `504 timeout` (30 s without a next part), `502 history_too_large` (64 MB). A history
  that opened is an audit entry `chat.open` (`{project, sid}`).
- Messages, answers and the other steps of a chat are commands (`session_*` of `POST /api/action`).
- Files of a message do not go in the command. The page uploads each one with `POST /api/files` (at most 10 MB), and
  `session_send` has only `files: [{id, name}]`, at most 20. The node gets the files from the hub, saves them where the local
  panel does, confirms each one, and then sends the message.
- The hub keeps a file in `<DataDir>/files/<node_id>/<key>/<id>`, not encrypted, at most 500 MB in all. It deletes the file when
  the node has saved it, when the command is final, when the node is revoked, or 30 minutes after the upload or the command.
  The contents are never in the database, the audit log or the log of the server; the name is only in the command, and is
  erased with it.
- The node has 5 minutes for all files of a message, and its other commands wait during that time. When one file does not
  come, nothing is saved or sent, and the page gives the text and the files back.
- The node decides which session it gives: only one whose project is open to the hub, and none while the setting "Chats
  through the server" of that computer is off.
- A page that does not read loses its socket when 32 MB wait for it, and continues after its last event. The end of the
  sign-in and a sign-out close the socket.
- A proxy before the hub must pass WebSockets (see "nginx"). Without that the board works, and the chat and the node card
  name the cause.

## Panel demo mode (developers)

`aiflow ui --demo [--scenario NAME] [--port N] [--open]` serves the local panel page with fixture data, to compare
the UI with the design without a queue. It runs in the foreground until Ctrl+C, also outside a repository, on
`127.0.0.1:8766` by default. It never starts or calls the service, reads and writes no queue, and keeps its panel
token in memory: no `ui.pid`, no `panel.token`. An action answers success with the notice "demo mode: the action was
not run" and runs nothing.

| Scenario | `/api/state` |
| --- | --- |
| `board` (default) | the projects of the design v2.2.0: tasks in every main state, a paused project, review rounds, base branch CI green and red, a running goal |
| `goal` | the board with the goal at round 3: several rounds in its log |
| `goalhuman` | the goal waits for an answer to its question |
| `goalout` | the goal's rounds ran out: "Ещё 5 кругов" and "Снять цель" |
| `goaldeciding` | round 3 is over: the goal session decides what is next |
| `goalreached` | the goal is reached: its group is collapsed |
| `empty` | projects without tasks |
| `noprojects` | no projects |
| `loading` | the request hangs (up to 10 minutes): the page keeps its skeleton |
| `offline` | the connection breaks: the page says the service does not answer |
| `offlinestale` | the first state answers the board, then the connection breaks: the page keeps the last board dimmed under the banner "Служба не отвечает. Ниже — данные на hh:mm" |
| `console` | tasks for every console state: a working, a waiting and an idle session, past review rounds, a failed session, a task that waits for another and has no session, and a goal with two rounds. Only here do the open actions answer with a terminal, `/api/terminals` lists the opened ones, and `/api/terminal/{id}/ws` sends canned output and `size`. Input is ignored |

`GET /?demo=NAME` sets the cookie `aiflow_demo` of the browser, so one running demo shows every scenario: the command
prints a link for each. An unknown name gives the scenario of the command. The fixtures live in
`src/Aiflow.Web/Panel/Demo/DemoFixture.cs`; a new scenario is one entry of `Scenarios`.

## Build and test

Needs the .NET SDK of `global.json` and Node 24.2 or newer with npm: `dotnet build` and `dotnet run` build the page in `panel/` themselves,
the first time and after a change there. `-p:PanelDist=<folder>` embeds a ready `panel/dist` and needs no Node (the
Dockerfiles do so). To work on the page with instant updates, use its dev server or Storybook: [`panel/README.md`](../panel/README.md).

From `dotnet/`:

```
dotnet build -warnaserror
dotnet format --verify-no-changes
dotnet test
```

The image builds from the repository root (it embeds two texts of the plugin); `Dockerfile.dockerignore` lets in only the
build inputs. Its entrypoint is `dotnet aiflow.dll up --foreground --hub`:

```
docker build -f dotnet/Dockerfile .
```

CI: [`.github/workflows/dotnet.yml`](../.github/workflows/dotnet.yml) runs on every PR and push to `master`
(GitHub-hosted runners): the format check on Ubuntu, the build and the tests on Ubuntu and Windows, the tests of the
panel, the session holder, the window shell and the release scripts, and the end-to-end test, which also builds the
server image from `Dockerfile`. A PR also checks that the Windows publish keeps the ConPTY files (job `conpty`) and that the single file loads an app plugin on Windows and Linux (job `plugin-check`), and a
new push to it cancels its older run. A push to `master` builds the app packages, tests their install and publishes the
release `<version>`, then the new versions of [`app-plugins/`](app-plugins/README.md) into the branch `app-plugins`; its run
is never cancelled.
[`.github/workflows/hub-image.yml`](../.github/workflows/hub-image.yml) publishes `ghcr.io/tabacat/aiflow` on a push to
`master` (tags `edge` and `sha-<short>`) and on `v*` tags (`<version>`, `<major>.<minor>`, `latest`).

## End-to-end test

`e2e/` runs the whole chain in docker compose: the server image behind nginx with TLS, and a real aiflow node
with a stub project. The node is the build of `src/Aiflow` of the working tree on `PATH`, as the installed app, in an
image without Python.
The scenario: a code from `/api/nodes/pairings` → `aiflow node join` with it → the snapshot in `/api/state` →
`pause` through `/api/action` and the node's queue is paused → `enqueue` and the task is in the snapshot → the history of a
prepared session and a new event of it come through the WebSockets (again after the restart below) → a file of just
under 10 MB goes with a message through nginx to the disk of the node and leaves the server → stop the
server, the node keeps making queue passes → start the server, the node reconnects → revoke the node, it reports
`revoked` and makes no more requests (checked in the nginx access log for 30 s). CI job `e2e` runs it on every PR.

Prerequisites: Docker with compose v2 and Python 3.10+ for the driver script only (standard library only).
Run from the repository root:

```
python3 dotnet/e2e/run.py
```

It builds the images (both from the repository root context), runs every step with a deadline (a failure names the
step), prints `docker compose logs` of all services on failure and always ends with `docker compose down -v` and the
removal of the node image. A run takes a few minutes. `E2E_PORT` changes the host port of nginx (default `8443`, bound
to `127.0.0.1`; in GitHub Actions a free port); `E2E_KEEP=1` leaves the containers and the node image for a look around
(then `docker compose -p aiflow-e2e down -v --rmi local` and `docker image rm aiflow-e2e-node`). The test network takes
a `/24` of `10.213.0.0/16` that no Docker network on the host uses, and in GitHub Actions the compose project is named
after the run, so parallel runs on one Docker host do not collide.

The protocol contract, the panel and the node of the end-to-end test all come from the same commit: there is nothing
to bump.

Test sign-in: the server in the test runs with `ASPNETCORE_ENVIRONMENT=E2E` and `Aiflow__TestAuth=true`.
`POST /e2e/login {"user": "<name>", "groups": ["aiflow"]}` then signs in the normal cookie session (`204`); the rest is
the real path: the group policy, `GET /api/session` and the antiforgery token, the `login` audit entry. OIDC is not
registered, and a page without a session answers `401`. It is safe because it cannot be turned on by accident: the
flag works only together with the `E2E` environment, the flag in any other environment stops the start, a loud
warning is logged at start, and without the flag `/e2e/login` does not exist and the OIDC settings stay required.

## Deployment

### Settings (environment variables)

| Variable | Default | Meaning |
| --- | --- | --- |
| `Aiflow__PublicOrigin` | none | Public origin, `https://host` without path and trailing `/`. Validated at start when set. |
| `Aiflow__KnownProxies` | empty | Comma-separated IPs or CIDRs of reverse proxies whose `X-Forwarded-For` / `X-Forwarded-Proto` are trusted. Empty: only loopback is trusted. An invalid entry stops the start. |
| `Aiflow__DataDir` | `/data` in the image, `./data` otherwise | Folder with the SQLite file `aiflow.db`, the DataProtection keys in `keys/` and the files of chat messages on their way in `files/` (at most 500 MB, for minutes; no backup needed). |
| `Aiflow__Lang` | `en` | Panel language (`ru` or `en`; another value stops the start): the page, the manifest and `lang` of `GET /api/state`; never taken from a node. The notifications have it too. |
| `Aiflow__PushHosts` | `fcm.googleapis.com,updates.push.services.mozilla.com` | Comma-separated exact host names of the push services that the server may call (see "Notifications"). An entry with a scheme, a port, a path or `*` stops the start. |
| `ConnectionStrings__Aiflow` | `Data Source=<DataDir>/aiflow.db` | Overrides the database connection string. |
| `Oidc__Authority` | none, **required** | OIDC issuer URL (Authelia), absolute `https://` URI. |
| `Oidc__ClientId` | none, **required** | OIDC client id. |
| `Oidc__ClientSecretFile` | none, **required** | Path to a readable file with the client secret, never the secret itself. Read once at start, surrounding whitespace trimmed. |
| `Oidc__AllowedGroups` | `aiflow` | Comma-separated groups; a user needs at least one of them. Compared case-sensitively. |
| `Oidc__GroupsClaim` | `groups` | Claim with the user's groups (ID token or userinfo). |
| `Aiflow__TestAuth` | `false` | Test sign-in for the end-to-end test instead of OIDC (see "End-to-end test"). Allowed only with `ASPNETCORE_ENVIRONMENT=E2E`; in any other environment the start fails. Never set it on a real server. |
| `ASPNETCORE_URLS` | `http://+:8080` (image) | Listen address. |

On start the app creates the data folder and applies all pending EF Core migrations. If a migration fails, the process exits.
The app also refuses to start when an OIDC setting marked required is missing or the secret file cannot be read.

Persist and back up `/data`: it holds the database, the DataProtection keys (`/data/keys`), the key of the server
(`node-server-key.pem`) and the key of the notifications (`push-vapid-key.pem`). The container runs as the non-root user `app` (UID 1654).

### docker compose

```
printf '%s' '<client secret>' > oidc_client_secret.txt   # readable by UID 1654 in the container; do not commit it
docker compose up -d
curl http://127.0.0.1:8080/healthz
```

See [`docker-compose.yml`](docker-compose.yml). It runs the published image `ghcr.io/tabacat/aiflow:edge` (the latest
build of `master`); put a `sha-<short>` tag there to pin one build. It publishes the port on `127.0.0.1` only: put a reverse proxy in front. `AIFLOW_PORT` changes the host port.
The image has no shell and no curl, so the compose file has no `healthcheck`; use `/healthz` from the proxy or a monitor.

### nginx

```nginx
server {
    listen 443 ssl;
    server_name aiflow.example.com;

    # ssl_certificate ...; ssl_certificate_key ...;

    client_max_body_size 11m;

    location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;                      # these three lines: WebSockets, for the chats
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto $scheme;
    }
}
```

Set `Aiflow__KnownProxies` to the address nginx connects from (for nginx on the host and a published port, the Docker bridge gateway, for example `172.16.0.0/12`). Headers from other addresses are ignored.

The three WebSocket lines are for the chats. An installation from before the chats needs them added once. Both sides send a
ping every 20 s, so the default `proxy_read_timeout` of 60 s is enough.

`client_max_body_size 11m` is for the snapshots of the computers and for the files of chat messages. With a smaller value
nginx refuses a larger file, and the page names this line.

### Authelia OIDC client

Add a client to the Authelia configuration (`identity_providers.oidc.clients`):

```yaml
- client_id: aiflow
  client_name: aiflow
  client_secret: '$pbkdf2-sha512$...'   # hash of the secret stored in Oidc__ClientSecretFile
  public: false
  authorization_policy: two_factor
  redirect_uris:
    - https://aiflow.example.com/signin-oidc
  scopes: [openid, profile, email, groups]
```

Users in a group listed in `Oidc__AllowedGroups` (default `aiflow`) are allowed in.

The cookies are `Secure`: sign-in works only over HTTPS (behind nginx with `X-Forwarded-Proto: https` from a known proxy),
not on a plain `http://` local run.

## Sign-in and the user API

- Sign-in: OIDC authorization code with PKCE (`S256`), callback `/signin-oidc`. Claims come from the ID token and the
  userinfo endpoint; tokens are not stored. The session is the cookie `__Host-aiflow` (`HttpOnly`, `Secure`,
  `SameSite=Lax`). It lasts 30 days from the sign-in, also after the browser is closed, and then ends whatever the
  activity: the next sign-in reads the groups again. Group membership is read at sign-in only: a user removed from
  the group in Authelia keeps access until the session ends, at most 30 days. A change of `Oidc__AllowedGroups`
  applies at once to every session.
- To end all sessions at once: stop the hub, delete the folder `<DataDir>/keys` (`/data/keys` in the image) and start
  the hub again. Every user signs in once more; nodes are not affected.
- Access: policy `user` — signed in and at least one group from `Oidc__AllowedGroups`. On `/api/*` without a session:
  `401 {"error":"unauthorized"}` (no redirect); without an allowed group: `403 {"error":"forbidden"}`. Pages without a
  session redirect to Authelia; without a group they answer `403`.
- Path split: `/node/*` never reads the user cookie; `/api/*` and pages accept only the cookie session.
  `/healthz` is anonymous.
- Antiforgery: every `/api/*` request other than `GET`, `HEAD`, `OPTIONS` needs the header `X-Aiflow-Token` with the
  token from `GET /api/session` (bound to the user and to the cookie `__Host-aiflow-af`); otherwise
  `400 {"error":"antiforgery"}`.

| Endpoint | Answer |
| --- | --- |
| `GET /api/session` | `{"user": "<preferred_username>", "name": "<name or null>", "token": "<antiforgery token>"}`. The panel calls it at load and sends `token` as `X-Aiflow-Token` on every `POST`. |
| `POST /api/logout` | `200 {}`; ends the session and removes the devices of this sign-in that get notifications. |
| `GET /api/push` | `{"public_key"}`: the key for the subscription of a browser. `503 not_configured` without `Aiflow__PublicOrigin`. |
| `POST /api/push/devices` `{"endpoint", "p256dh", "auth"}` | Adds the browser: `{"id", "events", "projects", "last_error"}`. `events` are of `question, plan, human, failure` (the default), `finished, queue`; `projects`: keys `<node_id>/<project_key>`, `null` = all. `400 push_host`: the push service is not allowed. At most 20 devices of a user: the one that was not open for the longest time goes. Audit: `push.on` (`{device, host}`). |
| `POST /api/push/devices/sync` `{"endpoint"}` | The device of this browser, which goes on with the current sign-in; the page sends it at load. `404`: the user has no such device. |
| `PATCH` · `DELETE /api/push/devices/{id}` | Changes `events` and `projects`; removes the device (audit: `push.off`). A device of another user is `404`. |
| `POST /api/push/devices/gone` `{"endpoint", "tag"}` | This browser shows the notification no more, so nothing changes it later; the service worker sends it. `404`: the user has no such device. |
| `POST /api/push/devices/{id}/test` | Sends a test notification, which changes without a sound to "The test is over" after 60 s. `502 push_failed` with the reason. |
| `GET /api/audit?before=<id>&limit=<n>` | `{"entries": [{"id", "at", "actor", "ip", "action", "details"}], "next": <id or null>}`. Newest first; `before` is an exclusive entry-id cursor; `limit` defaults to 50 and is clamped to 1..200; pass `next` as `before` for the next page. Invalid values: `400`. |
| `GET /api/nodes` | `{"nodes": [{"id", "fingerprint", "name", "status", "created_at", "approved_at", "approved_by", "last_seen", "online", "plugin_version"}]}`; `fingerprint` = first 20 characters of `id` in groups of 4. `status` is `outdated` or `approved`, in this order, then by name. A revoked node is not in the list. |
| `POST /api/nodes/pairings` | `200 {"id", "code", "origin", "expires_at"}`: a one-time code for a computer; no other answer has the code. `429 too_many_codes` (10 wait already), `503 not_configured` (no `Aiflow__PublicOrigin`). Audit: `node.pairing_created`. |
| `GET /api/nodes/pairings/{id}` | `{"status": "waiting" \| "used" \| "expired", "node"?}`; `node` is the computer that used the code. An unknown id is `expired`. |
| `POST /api/nodes/{id}/revoke` · `/rename` `{"name"}` | `200` with the node. `404 not_found`; `409 conflict` (already revoked); rename: name trimmed, 1–64 characters, no control characters, else `400 bad_request`. A revoked node's sessions end at once, and it leaves the list; its key stays refused. Audit: `node.revoke` (`{node_id, name}`), `node.rename` (`{node_id, from, to}`) with the user and IP. |
| `GET /api/state` | `{"version", "lang", "service": true, "now", "projects": [...]}`: the projects of every approved node with a snapshot, `key` = `<node_id>/<project_key>`, each with `node: {"id", "name", "online", "last_seen", "plugin_version", "snapshot_at", "live"}`; `online` = seen within 90 s, `live` = its chat socket is open. `chats: true` of a project: its chats can be opened; `chat_files: true`: their messages can have files (an older app does not send it). An offline node keeps its last snapshot. |
| `POST /api/action` `{"project": "<node_id>/<key>", "action", "id", "value", "later"}` | Only the actions `tick, pause, resume, retry, approve, undo, cancel, cancel_preview, hold, unhold, auto_approve, amend, after, set_description, set_explorer, set_reviewer_model, enqueue, get_settings, get_project_config, set_project_config, goal_rounds, open_session, open_reviewer, open_orchestrator` and all `session_*` (the remote actions of the registry that the node protocol v2 carries); others: `400 local_only`. `enqueue` needs `value.title` and `value.text`. Unknown node or project: `404 unknown_project`. Waits up to 15 s for the node: `200` with the node's data, `400 {"error": "<node error>"}`, or `202 {"queued": true, "command": "<id>"}`. Body ≤ 512 KB: a message can have 100 000 characters. `session_send` can have `value.files: [{"id", "name"}]`, at most 20; `410 file_gone` when one is not there for this project. |
| `POST /api/files?project=<node_id>/<key>` | The body is the raw file, at most 10 MB; no name. `200 {"file": "<id>"}` for `session_send`. `404 unknown_project`, `503 chats_off`, `413 too_large`, `507 storage_full`. |
| `GET /api/commands/{id}` | `{"id", "status", "project", "action", "task", "created_at", "expires_at", "delivered_at", "issued_by", "result"}`; `result` is `{"ok", "data", "error"}` or `null`. |
| `GET /api/settings?project=<node_id>/<key>` | `get_settings` through the node, answered like `POST /api/action`. `test_command` and `worktree_setup` are always removed. |

Some options of a project are changed only on its machine, in the local panel or in `.aiflow/config.json`. They are the
commands that run there and the rules of approval and merge: `protected_paths`, `goal_keep_paths`, `plan_check`,
`goal_auto_approve`, `review_identity`, `nit_rounds`, `max_diff_chars`, `review_shared_files`, `require_ci`, `ci_appear_minutes`,
`watch_integration`, `wait_workflows`, `labels.*`, `base_branch`, `gh_account`, `permission_mode`. `get_project_config`
does not send them to the hub. A `set_project_config` that sets or resets one of them is refused by the node as a whole:
`400` with the option in `fields`, and nothing is written.

Errors of the user API: `{"error": "<code>", "message": "<text>"}`.

The audit log records `login` (details `{"allowed": true|false}`, also for users without a group) and `logout`;
the actor is `preferred_username` (or `sub`), the IP is the client address after the forwarded headers.
Commands add `command.issue`, `command.rejected`, `command.result` (actor `node:<id>`) and `command.expired`
(actor `server`, exactly once per command). Notifications add `push.on` and `push.off`.

> **Warning:** do not put Authelia forward-auth (`auth_request`) on the aiflow host. The server authenticates users through OIDC and nodes through their own keys; a forward-auth gate in front would block the node requests.
