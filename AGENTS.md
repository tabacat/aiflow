# Takt (`claude-plugins`)

Task queue and desktop/web panel for background AI coding sessions.

## Repository layout

- `dotnet/` — main .NET 10 app (`Aiflow.slnx`, binary `takt`): CLI (`src/Aiflow`), core (`Aiflow.Core`), session/GH tools (`Aiflow.Tools`), queue/review (`Aiflow.Queue`), view/stats (`Aiflow.View`), web server/hub (`Aiflow.Web`), local service & actions (`Aiflow.Service`), app-plugin contracts/host (`Aiflow.Plugin*`), and published app plugins (`app-plugins/`, including `Cli*` and `RecurringTasks`). Tests live in `dotnet/tests/<Project>.Tests` with shared fakes in `Aiflow.Testing`.
- `panel/` — Svelte 5 + TypeScript + Vite + Storybook UI embedded into `Aiflow.Web`.
- `holder/` — Bun/TypeScript session holder (`takt-holder`) implementing `adapter` and `acp` runners and `takt-events/1`.
- `desktop/` — Windows Electron shell (`takt-desktop.exe`) wrapping the local panel.
- `plugins/takt/` — Claude Code plugin texts (agents, skills, hooks, monitors, `cli/TAKT.md`). Embedded into `Aiflow.Core` at build time.
- `docs/` — architecture index (`docs/ARCHITECTURE.md`), workflow and plugin docs, screenshots.
- `tools/readme-shots/` — script for capturing demo panel screenshots.

## Commands

Run only the checks scoped to what you changed locally; CI (`.github/workflows/dotnet.yml`) runs full builds and suites.

- **dotnet** (from `dotnet/`):
  - Targeted tests: `dotnet test tests/<Project>.Tests --filter "<TestName>"`
  - Format check (changed files): `dotnet format --include <files> --verify-no-changes`
  - Build check: `dotnet build <Project.csproj> -warnaserror`
- **panel** (from `panel/`, Node 24.2+):
  - Type check: `npm run check`
  - Tests: `npm test` (or `npx vitest run <file>`)
  - Build: `npm run build`
- **holder** (from `holder/`): `bun test`
- **desktop** (from `desktop/`): `npm run check`, `npm test`

## Conventions

- **Layering (`dotnet/`)**: lower projects never reference higher ones; `Aiflow.Web` references only `Aiflow.Core` and `Aiflow.View`.
- **Tests**: never invoke real `claude`, `gh`, `opencode`, or external CLIs; use fakes from `Aiflow.Testing`.
- **i18n**: user-visible UI/service strings are bilingual via `L(ru, en)`; CLI help (`-h`) is English-only.
- **Public repo**: never commit personal paths, logins, tokens, or emails.
- **Takt state**: never edit `.aiflow/` or `.takt/` directly; never stage `.agents/hooks.json`, `.agents/plugins/takt-session/*`, or `.agents/agents/*`.

## Context & token hygiene

- **Do not read large docs or fixtures in full**: `dotnet/README.md`, `plugins/takt/README.md`, `plugins/takt/CHANGELOG.md`, `docs/takt-workflow.md`, and `panel/src/fixtures/*.ts` are 50–330 KB each.
- Detailed architecture notes live in `docs/arch/*.md` and app-plugin guides in `docs/plugins/*.md`. Keep them out of planner/worker main context — delegate targeted reads to `explorer` subagents, `takt-lsp`, or `git grep -n <pattern> -- <file>`.
- Prefer `panel/README.md` only when working on `panel/` sections.
