# Service, Desktop & Panel

## Local service (`dotnet/src/Aiflow.Service/`)

References `Microsoft.AspNetCore.App`. `Aiflow.Web` does not reference `Aiflow.Service`; the service supplies `ChangeFeed`, `ISessionCache`, `IEventSink`, and `IPanelTools`.

- **Lifecycle**:
  - `ServiceClient`: project registry, global config, tokens, `PanelAction`, `Poke` (pipe `hurry <root>` wakes project pass immediately on turn end / review end / queue command), `Forget`. `ServiceClient.PanelToken` & `OwnerFiles` enforce owner-only permissions.
  - `ServiceState`: `service.lock`/`service.json`, `Spawn`, `Stop`, `Ensure`, `Outdated`, `SettleLang`, `OpenWindow` (order: `desktop\takt-desktop.exe` → installed PWA → browser `--app` → default browser; browser receives `SignInLink`, desktop shell fetches one-time link via `panel_link`).
  - `ServiceHost` (`Serve.cs`, `Passes.cs`, `Channel.cs`, `StartUpSteps`): service mutex, project passes under `monitor.lock`, `tick_error.json`, `Hurry`, config migrations, 6h release check (`ReleaseCheck`), event relay (`EventRelay`), embedded `PanelHost` (`Aiflow.Web` local mode, retried every 30s), `ToastTexts`/`ToastQueue`, `SessionCache` (`ISessionCache`, 3s refresh, `repo_urls.json`).
  - `ServiceSeams`: injectable seams wired by `Aiflow/Commands/ServiceCommands.cs`.
- **Panel actions (`Actions/`)**: `PanelActions.Handlers(PanelContext)` dispatches to `PanelActions.*.cs` (projects, queue, tasks, sessions, settings, tools, holder, workflows) plus `UpdateActions`, `NodeActions`, `ProjectSettingsActions`, `MachineSettingsActions`, `ActionReplies`, `ActionTexts`, `RemoteState` (sanitizes snapshots and command outputs for hub — strips paths, tokens, commands).
- **CLI detection & limits**:
  - `CliTools/CliDetector`: probes enabled CLI plugins via `cli.detect` in parallel (60s cache).
  - `Limits/LimitsMonitor`: polls plugin `cli.limits`, sets `LimitHolds` when `limits_approval` threshold is crossed (default notes in `LimitStates.Note`, cleared by `allow_limit`).
  - `Limits/SubscriptionAccount`: computes irreversible `account` fingerprint so hub merges identical subscriptions across machines without leaking credentials. Snapshot hash ignores clock-only changes in `limits`; group/approval/hold changes push immediately (`ServiceHost.NodeStateChanged`). `project_groups` and `allow_limit` are machine-wide commands (`NodeCommands.TryComputerValue`).
- **Desktop & installer (`Desktop/`)**: `SessionTabs`, `WindowFocus` (Win32), `Opener`, `PluginCliModels`, `Launcher`, `Autostart` (Windows `Run` + Startup shortcut, Linux `.desktop`; no macOS .NET build), `DesktopPlaces`, `DesktopVerb` (`takt desktop service|open|url|mcp`), `AppProtocol` (`HKCU\Software\Classes\takt`), `InstallHooks` (PATH, autostart, `takt://`, Start menu, service start; uninstall reverts while keeping `~/.takt`), `UserPath`, `LegacyCleanup`, `AppUpdate` (Velopack on Windows, `install.sh` on Linux).
- **Hub node (`Node/`)**: `NodeFiles` (`~/.takt/node/`: `node.json`, `status.json`, `passes.json`), `NodeIdentity` (ECDSA P-256 `key.pem`), `NodePairing`, `NodeHttp` (`SSL_CERT_FILE`/`SSL_CERT_DIR`), `NodeCli` (`Pair`/`Join`/`Leave`/`Status`), `PanelNode` (`IPanelNode`), `NodeClient` (`INodeClient`: `node-state` gzip snapshots, `node-commands` long-poll with `seen.json` deduplication, sealed sessions, auto-pickup of `join`/`leave`).
- **Terminals (`Terminal/`)**: `TerminalHost` on Porta.Pty (1 MB scrollback per console, one per session). Windows ships bundled ConPTY (`conpty.dll` + `x64\`/`arm64\OpenConsole.exe` next to `takt.exe` via `KeepConPtyOutOfBundle` in `Aiflow.csproj`; `dotnet run` falls back to system conhost).
- **Home coordinator**: `AppFiles/home/takt-home.md` written to `<home>/.claude/skills/takt-home/SKILL.md` (`Aiflow.Queue/HomeCoordinator`, `coordinator_chat.json`, `open_orchestrator` with `home: true`, local panel only).

## Windows desktop shell (`desktop/`)

- Electron TypeScript wrapper (`npm run check`, `npm test`, `npm run package`), packaged into Velopack as `current\desktop\takt-desktop.exe`.
- Frameless window with panel header as `titleBarOverlay`, single instance, waiting page while service is down, external links open in default browser.
- Only popped-out console (`/terminal/<id>`, `isTerminalWindow`) and UI preview (`/preview`, `isPreviewWindow`) open secondary windows (which outlive the main window). Closing the main window hides it; hidden shell pings service and exits when service stops.
- Fetches a one-time `panel_link` from service before each load (`--url` single-project link used once).
- Scripted checks/benchmarks must pass `--background` and a dedicated `--home` (transparent, unfocused, no taskbar button, full rendering).
- Taskbar jump list (`src/jumplist.ts`): frequent projects + "Add project", tracked in `<home>/desktop/projects.json` via `setProjects`/`projectOpened`; launches with `--project=<key>` or `--add-project` (`#chat=1&project=…` / `#add-project=1`). Tray menu: `Tray.cs`.

## Panel UI (`panel/`)

- Svelte 5 + TypeScript + Vite + Storybook (`panel/README.md` has commands, folders, and section contracts).
- Built automatically by `Aiflow.Web/Panel.targets` (hashes inputs against `panel/dist/.inputs`, runs `panel/scripts/build-for-app.ts` on Node 24.2+ with lock between concurrent builds; skipped on `-p:PanelDist=<dir>`, editor builds, and `dotnet format`).
- Pop-out console (`/terminal/<id>`, local only): coordinates via `BroadcastChannel("takt-terminal")` and `localStorage["takt.consoles.out"]`; closing sends `DELETE /api/terminal/{id}`.
- Task UI preview (`panel/src/sections/preview/`, local only): iframes `takt serve` at `http://localhost:<port>` (allowed by local CSP `frame-src http://localhost:*`, disallowed on hub), polls `serve_ready`, reloads when process `at` changes; pop-out `/preview` coordinates via `BroadcastChannel("takt-preview")` and `localStorage["takt.preview"]`.
- No `{@html}` in `panel/src` (Svelte escapes all values).
