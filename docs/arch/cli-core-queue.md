# CLI, Core, Queue & Search (`dotnet/`)

Paths below are relative to `dotnet/`. Solution: `Aiflow.slnx` (each project has `tests/<Project>.Tests`; shared fakes in `tests/Aiflow.Testing`).

## `src/Aiflow/` (executable `takt`)

- References all projects. Entry: `Cli.Run(args, stdin, stdout, stderr, CliSeams)`.
- `--version`: prints app version (`.github/scripts/app-version.sh`: stable `MAJOR.MINOR.PATCH` from `AppVersionPrefix` in `Directory.Build.props`, pre-release `<next>-<n>.g<sha7>`, local `0.0.0-dev`) without touching `~/.takt`, network, or hub assemblies (`RunHub` in `Program.cs` is `[MethodImpl(NoInlining)]`).
- `up --hub`: strips `--hub`/`--foreground` before arg parsing and invokes `CliSeams.RunHub` (`HubHost.Run`).
- `Args/`: argument parser (English-only help grouped by Queue/Tasks/Service/Setup, width via `COLUMNS`, usage errors exit 2; bare `takt` = `takt up --open`) and handler dispatch table.
- `Commands/`: `report`, `status`, `stats`, `tick` (`TickCommand`), `after`, `approve`, `reply` (`AgentCommands`), `model`, `amend` (`--moved`), `enqueue` (`WaitPlannerSessions`, panel links), `init` (`InitCommand`), `doctor` (`DoctorCommand`), `gh-env` (`GhEnvCommand`), `intake-rules` / `status --intake-rules` (`IntakeRulesCommand`), `chat` (`ChatCommand`), `search` (`SearchCommand`). `doctor`, `gh-env`, and `intake-rules` work outside a repo (`CliContext.RepositoryRoot == null`).
- `review` / `review-plan`: call `ReviewRound.Main` / `PlanReview.Main`.
- `CliSeams`: injectable seams (repo root, processes, `claude`/`gh`, clock, `ServiceClient`, sleep, hub) for tests.
- Publish with `-r <rid>`: self-contained single-file ReadyToRun; without RID (Docker): framework-dependent.

## `src/Aiflow.Core/`

- **State & history**: `TaskHistory` (`seq` written only by `Add` on create/SetState/cancel), `EventText` (toast & push summaries), `NotifiedVersion` (`plan_at`/`stop_at` guard on notification buttons), `ReviewApproval` (`approved.json`), `TaskApproval` (plan/review approval fields; transitions live in `Dispatcher.Approval.cs`).
- **Config & paths**: `AiflowPaths.Home()` (`TAKT_HOME` or `~/.takt`), `BuildInfo` (`Version`, `IsDev`, `Numeric`), `ProjectOption.LocalOnly` (local-only options), `BranchName` (git ref rules), `AttachedFolders` (`folders` config key: validation, prompt block, `--add-dir`, `write` roots, `folder_times`, "changed after the plan" marker, 60s cached status; stripped from hub snapshots).
- **i18n**: `Lang` (`TAKT_LANG` → `<home>/config.json` `lang` cached by path/mtime/size → `en`; `Lang.L(ru, en)`, `Lang.Forget()`), `LDict`.
- **Embedded texts**: `AppFiles` (`AppFiles/prompts/*`, `AppFiles/templates/*`, `agents/*.md`, `plugin/skills/…`, `plugin/TAKT.md` linked from `plugins/takt/cli/`; `AppFiles.FilePath` materializes to `~/.takt/app/<version>/`).
- **Service IPC & desktop**: `ServiceInstance` (one service per home dir: 16-hex SHA-256 key, mutex `Global\takt-service-<key>`, start gate `Global\takt-start-<key>`, pipe `takt-<key>` JSON lines: `ping`/`show`/`stop`/`panel_link`; server is `Aiflow.Service.ServiceChannel`), `PanelLinks`, `DesktopCommands` (`takt desktop …`, `ProtocolCommand` for `takt://`).
- **Limits & CLI tools**: `CliTools/` (`CliRegistry`, `CliToolConfig`, `CliCatalog` for `CliStates`/`CustomPrefix`; machine keys `tools` and `tools_setup` are not copied to projects), `LimitHolds` (`<home>/limits/approval.json`, written only by service), `Subscriptions.Of`, `LimitGate`.

## `src/Aiflow.Tools/`, `src/Aiflow.Queue/`, `src/Aiflow.View/`

- Layering: lower projects never reference higher ones; `Aiflow.Web` references only `Core` and `View`. Full per-class table in `dotnet/README.md`.
- **Panel state (`Aiflow.View`)**: `ViewState.cs` builds panel state and task rows (`ViewState.{Activity,Goals,Board,Times}.cs`), `BoardSessions` (sessions by stage + reviewer), `QueueHolds` (pauses + red base branch; entry in `ViewState.Parts.cs`), `ViewNodes` (JSON reader).
- **Review round (`Aiflow.Queue`)**: `ReviewRound.Main` runs steps from `Queue/Review/Round/` (`PreconditionsStep`, `LimitsStep`, `ProtectedPathsStep`, `CiStep`, `ReviewerStep`, `MergeStep`) over shared `RoundState`; all outcomes and files go through `RoundOutcome`.
- **Limit gates**: every autonomous turn checks `LimitGate` before acting (`HeldLaunch`/`HeldWake`/`HeldReview` in `Dispatcher.LimitHold.cs`, `RoundSetup`, `WaitingMessages`). `Launch`/`Wake` themselves do not check; a held step is retried on the next pass.
- **Manual CI/CD workflows**: `GH.Workflows.cs` (`ManualWorkflows`, `Runs`, `RunWorkflow`) and `ManualTrigger` (YAML `workflow_dispatch` inputs via YamlDotNet) in `Aiflow.Tools`. Cached in `queue.json` (`manual_workflows`) by `Dispatcher.Base.cs` (every 10 min or on new base commit), exposed via `ViewState`. Does not affect `base_ci`, pause, or base-fix. Triggered by `run_workflow` (`PanelActions.Workflows.cs`) only on base branch; queue command `workflow_started` enables per-pass run polling for 3 min. `NodeClient` records an "unknown, check GitHub" reply in `seen.json` before execution so crash replays never double-trigger.

## Past-task search (`takt search`)

Located in `src/Aiflow.Service/Search/`:

- `SearchStore`: `~/.takt/search.db` (SQLite FTS5 contentless table, WAL; written only by service, read-only by CLI; corrupt DB moved to `search.db.bad`, newer schema untouched).
- `SearchIndexer`: low-priority service thread syncing every 10s against `ServiceClient.RegisteredRoots` (if `null`, deletes nothing); indexes task texts first, then changed sessions (newest first); rows are retained even after session files are pruned.
- `SearchSources`: `<project>/<id>` task texts, non-reviewer sessions, coordinator chats.
- `SearchText`: normalizes both index and queries to plain words (prevents raw FTS5 syntax injection).
- `SearchQuery` / `SearchOutput`: matches all words per task (not per message), truncates output to 8000 chars, reads metadata from `task.json`.
- `ChatLog` (`Aiflow.Tools/Sessions/`) reads authored chat turns with stable indices; `Transcripts.Messages` is for the panel (includes tool lines, no authors). `Commands/SearchCommand` never reads raw session logs directly.
