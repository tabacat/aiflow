# Architecture

Compact repository map for Takt planners, reviewers, and subagents. Keep this index short and up to date.

> **Context hygiene:** Detailed subsystem notes live under `docs/arch/`. Planners and workers should not read those files in full — delegate targeted lookups to `explorer` subagents or `takt-lsp`.

## Top-level modules

- `dotnet/` — main .NET 10 solution (`Aiflow.slnx`, binary `takt`): CLI, core, queue/review, local service, web server/hub, app-plugin host, and published app plugins (`dotnet/app-plugins/`). Shipped via Velopack `Setup.exe` (Windows) and `dotnet/install.sh` (Linux); releases use `<version>` tags (pre-2.0: `app-v<version>`).
- `panel/` — Svelte 5 + TypeScript + Vite + Storybook UI embedded into `Aiflow.Web` (`Aiflow.Web/Panel.targets`; prebuilt via `-p:PanelDist=<dir>`). Commands and section rules: `panel/README.md`.
- `holder/` — Bun/TypeScript session holder (`takt-holder`), one process per active CLI session, supporting `adapter` (`takt-adapter/1`) and `acp` runners and writing unified `takt-events/1` logs.
- `desktop/` — Windows Electron shell (`takt-desktop.exe`) wrapping the local panel.
- `plugins/takt/` — Claude Code plugin texts (no binaries/scripts; hooks and monitors invoke `takt` from `PATH`): `agents/` (`orchestrator`, `designer`, `planner`, `worker`, `session`, `explorer`, `researcher`), `skills/` (`intake`, `discuss`, `resume`, `ui`), `cli/TAKT.md`, `hooks/`, `monitors/`, `.mcp.json`. Embedded into `Aiflow.Core` at build time (`AppFiles.PluginFiles`).
- `.claude-plugin/` — repository marketplace manifest pointing to `plugins/takt` (version is the commit SHA).
- `dotnet/protocol/` — node ↔ hub protocol v2 contract (JSON Schemas, examples, crypto vectors) and `session-events/` (`takt-events/1`).
- `docs/` — architecture index (`docs/ARCHITECTURE.md`), subsystem docs (`docs/arch/`), app-plugin guide (`docs/plugins.md`), workflow docs, and README screenshots.
- `tools/readme-shots/` — script for capturing demo panel screenshots.

## Detailed subsystem maps (`docs/arch/`)

Read on demand via `explorer` subagents:

- [CLI, Core, Queue & Search](arch/cli-core-queue.md) — `Aiflow` CLI, `Aiflow.Core`, `Aiflow.Tools`, `Aiflow.Queue` (review pipeline, manual CI/CD workflows), `Aiflow.View`, and `takt search` (SQLite FTS5).
- [Agent CLI Sessions & Holder](arch/sessions.md) — `Aiflow.Tools/Sessions/`, `takt-holder` (`adapter` & `acp`), CLI app plugins (`Cli*`), reviewer sessions, hooks, and built-in `takt lsp-mcp`.
- [Service, Desktop & Panel](arch/service-desktop-panel.md) — `Aiflow.Service`, `PanelActions`, `CliDetector`, `LimitsMonitor`, `NodeClient`, `desktop/` Electron shell, ConPTY terminals, and UI preview.
- [Web Server & Hub](arch/hub.md) — `Aiflow.Web` (`LocalAuth` vs `OidcAuth`), node protocol v2, snapshots, Web Push, commands, remote chats, panel assets, `e2e/`, and CI/release workflows.
- [App Plugins](arch/app-plugins.md) — `Aiflow.Plugin*` contracts, `Aiflow.PluginHost`, `AppPlugins` service, tabs, agent tools, plugin agents (`takt agent-mcp`), and `dotnet/app-plugins/`. Author guide: [docs/plugins.md](plugins.md).

## Conventions

- **Layering (`dotnet/`)**: lower projects never reference higher ones; `Aiflow.Web` references only `Aiflow.Core` and `Aiflow.View`.
- **Tests**: run `dotnet test` from `dotnet/`. `tests/Aiflow.Testing` provides fakes (`FakeClaude`, `FakeGh`, `TestCliPlugins`, `TempProject`, `FixedClock`) and fails if a test would spawn a real `claude`, `gh`, or `opencode`.
- **Checks**: `dotnet format --verify-no-changes`, `dotnet build -warnaserror`. CI (`.github/workflows/dotnet.yml`) runs format on Linux, build/tests on Windows & Linux, and `dotnet/e2e`.
- **i18n**: user-visible UI/service strings are bilingual via `L(ru, en)` (`TAKT_LANG`); CLI help (`-h`) is English-only.
- **Queue wakeup**: local events (turn end, review end, queue commands) wake the project immediately via the service pipe; `tick_seconds` polling remains only for GitHub and time-based triggers.
- **Public repository**: never commit personal paths, logins, tokens, or emails.

## External dependencies

- `gh` — PRs, labels, CI checks. Without it, a queue pass executes only local queue commands and fails with a reason.
- Agent CLIs (`claude`, `opencode`, `codex`, `qwen`, `cursor`, `antigravity`, `pi`, etc.) — integrated strictly via CLI app plugins (`dotnet/app-plugins/Cli*`, API 1.6–1.8) or custom user CLIs (`CustomSessionCli`). There are no built-in CLI implementations in core.
