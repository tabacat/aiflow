# Agent CLI Sessions, Holder, Hooks & LSP

## Session architecture (`dotnet/src/Aiflow.Tools/Sessions/`)

- No built-in CLI implementations exist in core. All agent CLIs (`claude`, `opencode`, `codex`, `qwen`, `cursor`, `antigravity`, `pi`, etc.) are CLI app plugins (API 1.6–1.8, `dotnet/app-plugins/Cli*`) resolved via `CliRegistry` + `CliBridge` and run through `PluginHolderCli` over `HolderCli`. User-added CLIs (`custom-<slug>-<8hex>`) run through `CustomSessionCli` over `HostedCli` (`takt agent-host <sid>`, `HostedTurn`).
- Legacy `gemini` CLI was removed; saved `gemini` resolves as an unknown CLI. Missing CLI plugins for saved `*_tool` or enabled `tools.<id>` surface `upgrade_prompt: true` in `get_tools` (no silent install).
- `SessionClis` is the single seam (`Sessions`) used by dispatcher, coordinators, session cache, panel tabs, and `takt chat`. Roles pick CLI by `*_tool`; each session record stores its `tool` (default `claude`). The session map is built purely from files so queue passes work even without CLIs installed.
- Before starting coordinators or sessions, `PluginHolderCli.CheckLaunch` calls `cli.check_launch` (API 1.8), distinguishing untrusted folders (`untrusted` → `NotTrustedError`, `home_trusted: false`) from missing/outdated CLIs.
- Model lists are cached per folder in `Aiflow.Service/Desktop/PluginCliModels` (`cli.models` with `work_folder`, 600s TTL, timeout ≥ 90s).
- Event log readers: `HolderEvents` (`takt-events/1`), `HostedEvents`/`HostedEventReaders`, and archival readers (`LegacyEvents`, `Transcripts`, `OpencodeMessages`).

## Session holder (`holder/`, `takt-holder`)

- Bun/TypeScript process, one per session, staged to `<home>/holder/<key>/` (`Holder/HolderInstall.cs`), surviving service restarts.
- Supports two runners (`launch.harness`):
  - `adapter` (`holder/src/stdio.ts`, `takt-adapter/1` over stdio) — for CLI plugins with custom adapters (`CliClaude`, `CliOpencode`, `CliCodex`, `CliCursor`, `CliAntigravity`, `CliPi`).
  - `acp` (`holder/src/acp.ts`, declarative `launch.acp`) — for standard ACP CLIs (`CliQwen`, etc.).
- Service writes `runner: "holder"`, `format: "takt-events/1"`, `launch`, `starting`, and `pending` under `HostedSessions.Update` lock (`HolderStart`). Service spawns holder via `DetachedProcess`, captures its output into `service.log` (single writer), and marks crashed/unstarted sessions `failed` immediately while waking the project queue.
- Holder writes unified `takt-events/1` logs (`dotnet/protocol/session-events/`), updates status (`waiting` + `waiting_for`, `thread_id`, `turn_at`, `ended_at`), accepts commands over pipe `takt-holder-<sid>` (`HolderChannel`: `send`, `answer`, `interrupt`, `close` with `if_idle`, `window`, `unsend`, `send_now`), compacts context at `window` threshold (when CLI supports `compact`), and exits after `session_idle_minutes`.
- Amendments wait in `queued` (`with_answer`) and flush right after the answer (`Dispatcher.SyncHeld`). `send_now` cancels a question or interrupts a turn. On usage limits, holder returns messages to `pending` with `limit_wait`; `WaitingMessages` resumes after reset (up to 3 consecutive retries).
- Cross-CLI features (`session_window`, `session_model`, `session_models`, `ChatMove` + `Sessions/Handover.cs`, `session_edit` rewind/correction) all route uniformly through `CliRegistry` capabilities.
- Panel integration: `PanelActions.Sessions.cs` (`session_send`/`answer`/`interrupt`/`continue`/`window`/`tools`/`models`/`model`), `GET /api/session/{sid}/history`, and WebSocket `/api/live` via `ISessionFeed` (`Service/Sessions/SessionFeed.cs`).

## Reviewer sessions

- Reviewer (`reviewer_tool`, `reviewer_model`) and plan review run on any CLI plugin with `SupportsReviews` or a custom CLI:
  - Hosted holder session (`Queue/Review/Reviewer.Hosted.cs`, `PluginHolderCli.ReviewerLaunch` with `launch_fixed` and read-only permissions; subsequent rounds resume `hosted_sid` from `reviewer.json`), or
  - One-shot read-only run (`Queue/Review/OneShotCommand.cs`, `Reviewer.OneShot.cs`, e.g. `takt-holder once`).
- Project-specific instructions (`.opencode/takt-reviewer.md`, `.opencode/takt-plan-reviewer.md`) and project rules (`ReviewTexts.ProjectRules`) are read from `origin/<base_branch>`.
- Panel opens reviewer as a read-only chat; external terminal uses `takt session-events <sid> --follow`.

## Plugin harnesses, hooks & built-in LSP

- Shared files (`plugins/takt/cli/TAKT.md`, `plugins/takt/skills/`) are embedded as `plugin/` (`AppFiles.PluginFiles`) and staged to `<home>/app/<version>/plugin/` (`PluginStage.StageShared`) for CLI plugins. All harnesses come from CLI plugins (`Harnesses.Resolve` → `PluginHarness`); `takt plugin install|update` and `takt mcp install` delegate to them.
- Hooks: `takt hook <name> --cli <cli> [--plugin]` (`Hooks/HookCommand.cs`): with `--plugin` inside a managed session (`TAKT_SESSION`), exits immediately; all `--cli` calls route through `CliRegistry` → `RunPluginHook`.
- Built-in multilingual LSP MCP server: `takt lsp-mcp [--cwd <dir>] [--plugin]` (`Aiflow.Service/Lsp/`: `LspConfig`, `LspProcess`, `LspClient`, `LspPool`, `LspMcpServer`) — lazy LRU pool of language servers (TS/JS, C#, Python, Go, Rust + optional `lsp.json`), monorepo subproject resolution, Win32 Job Object process-tree cleanup, and no-op under `--plugin` in `TAKT_SESSION`.
- Tests (`tests/Aiflow.Testing/TestCliPlugins.cs`, `FakeAgentCli.cs`, `FakeCodex.cs`) never launch real CLIs.
