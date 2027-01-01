# Web Server, Hub & CI (`dotnet/src/Aiflow.Web/`)

ASP.NET Core minimal API library (.NET 10, `OutputType=Library`, namespaces `Aiflow.Server.*`). One server built by `WebHost.Build(builder, AuthMode)` (security headers, mode middleware, `/api` group, shared routes, mode routes). Hub entry: `HubHost.Run(args)` (`takt up --foreground --hub`). `Data/AiflowDbContextFactory` supports `dotnet ef`.

## Server modes (`Modes/`)

- `ActionRegistry`: ordered action table (`RemoteOk`, `Need`). `IProjectSource` supplies projects for `/api/state`; `IActionTarget` executes `/api/action` and `/api/settings`.
- **Hub (`OidcAuth`)**: OIDC sign-in, 30-day non-sliding cookie, `AllowedGroupRequirement`, antiforgery, DataProtection, SQLite migrations, rate limits, node endpoints, body ≤ 512 KB. `NodeProjects` reads node snapshots; `NodeCommands` dispatches remote actions (`Accepts` excludes `rerun_ci`). `TestAuth` (`POST /e2e/login`) allowed only with `Takt:TestAuth=true` and `E2E` environment.
- **Local (`LocalAuth`)**: Kestrel bound to `127.0.0.1`, validates `Host` and `X-Takt-Token` / sign-in cookie (`PanelSignIn`: 5-min single-use `/signin?code=` signed with panel token & bound to port, `HttpOnly`/`SameSite=Strict` cookie `takt_panel_<8hex>`; new `panel.token` revokes all sessions). Unauthenticated `/` and `/terminal/{id}` return 401 sign-in page; other routes 403; only `/signin`, static assets, and PWA files (`IsPublic`) are public.
  - `LiveRoutes` (`/api/live` WebSocket with `?token=` and panel `Origin`): streams board diffs (`StateFeed` collects only when clients are connected, on `ChangeFeed`, on demand, or every 5s) and open chat events.
  - `LocalProjects` (`ViewState` + `ISessionCache`), `LocalActions` (400 `bad_command`, 403 `local_only`, 404 `unknown_project`; handlers from `Aiflow.Service`), `LocalRoutes` (GET `/api/tray`, `/api/daily`, `/api/script_log`, `/api/agent_result`, `/api/version`, `/api/usage`, `/app-preview`, `/app-data`), `POST /api/notify` (notify token + CORS).
  - Optional local state providers: `IPanelNode` (`node`), `IPanelLimits` (`limits`), `IPanelPlugins` (`app_plugins`), `IPanelTools` (MCP tools & chat app page), `ITerminalHost` (`TerminalRoutes`: `/api/terminals`, `/api/terminal/{id}`, `/api/terminal/{id}/ws`).

## Hub subsystems

- `Options/`: `AiflowOptions`, `OidcOptions`, `ProxyList` (`Takt:KnownProxies`).
- `Data/`: `AiflowDbContext` (SQLite), `Entities.cs` (`Nodes`, `Snapshots`, `Commands`, `Audit`, `PushMarks`, `PushDevices`, `PushMessages`, `PushShown`), `Data/Migrations/`.
- `Nodes/` (protocol v2, `dotnet/protocol/README.md`):
  - Shared crypto: `NodeKey` (ECDSA P-256), `PairingCode`, `NodeHandshake` (AES-256-GCM sealing).
  - Hub: `ServerKey` (`<DataDir>/node-server-key.pem`), `PairingCodes` (in-memory, 10 min, max 10), `NodeSessions` (in-memory, 1h, seq numbers), `SealedRequests`, `NodeRegistry`, `NodeEndpoints` (`/node/v2/pair|session`; `/node/v1/*` → 426), `NodeRateLimits`, `NodeCleanupService` (5-min sweep: expires commands, prunes finished >7d / chats >15m, deletes expired chat files), `NodeProtocol` (`X-Takt-Protocol`).
  - Admin API (`Api/NodeAdminEndpoints.cs`): `/api/nodes`, `/api/nodes/pairings`, `revoke`, `rename` (audited in same transaction).
- `State/`: `SnapshotReader` (gzip, 10 MB compressed/uncompressed limit, validates `seq` & `projects[].key`), `SnapshotStore` (single upsert per node on strictly greater `seq`, triggers `PushQueue` in same transaction), `StateEndpoints` (`PUT /node/v2/state`).
- `Push/` (Web Push): `PushEvents` (15-min window or still waiting), `PushTexts`, `PushQueue` (`PushMessages` + `PushShown` silent replacement 30s after task stops waiting), `PushDelivery` (up to 4 devices concurrently), `PushSender` (RFC 8030), `PushEncryption` (RFC 8291), `PushKey` (RFC 8292, `<DataDir>/push-vapid-key.pem`), `PushHosts` (`Takt:PushHosts`), `PushDevices`, `PushEndpoints` (`/api/push*`), `PushWorker` (`/sw.js`). Subscription endpoints are secrets (only host logged).
- `Commands/`: `CommandStore` (conditional updates + audit in one tx; expiry only via `ExpireOverdueAsync`), `CommandSignals` (in-process), `CommandTimings` (10m TTL, 2m redelivery, 15s wait, 30s long-poll; real time, not `TimeProvider`), `CommandEndpoints` (`poll`, `result`), `BodyReader`.
- `Chats/` (memory-only text): `ChatEndpoints` (`/node/v2/live`, `/api/live`, `/api/session/{sid}/history`, `/api/files`, `/node/v2/files/{id}`, `/taken`), `ChatFiles` (`<DataDir>/files/<node>/<project>/<id>`, 30m TTL, 500 MB cap, no DB rows), `ChatHub` (per-subscription seq; `Revoke` closes all), `JsonSocket` (`SocketSeal`, 20s ping), `ChatLimits`. Node enforces project ownership (`SessionAccess`) and runs `NodeChats`/`ChatParts`/`RemoteFiles`. Controlled by `remote_chats` (`set_remote_chats`); command text wiped on completion.
- `Panel/`: `PanelAssets` (validates `__AIFLOW_*__` placeholders and referenced assets at startup), `PanelEndpoints` (CSP + nonce on `/`, immutable `/assets/{file}`, `/licenses/{file}`, PWA files), `SecurityHeaders` (`nosniff`, `no-referrer`, `X-Frame-Options: DENY`). Language via `Takt:Lang` (`ru`/`en`).

## Hub conventions, tests & CI

- **DB**: UTC `DateTime` only (not `DateTimeOffset` for SQLite EF comparisons); lowercase string statuses. Add migration: `dotnet tool restore && dotnet ef migrations add <Name> --project src/Aiflow.Web --output-dir Data/Migrations`. Tests use real SQLite (never EF InMemory).
- **Time & auth**: inject `TimeProvider` (`ManualTime` in tests), except real-time waits in `CommandTimings`. `/node/v2/*` has no ASP.NET auth scheme — authenticated by `SealedRequests`.
- **Packages**: centralized in `Directory.Packages.props`; SDK pinned in `global.json`.
- **Tests (`tests/Aiflow.Web.Tests/`)**: `AiflowFactory` (`WebApplicationFactory<HubEntry>`), `NodeTestHost`, `ProtocolSchemas`, `PanelTests`, `LocalHost` (real Kestrel on port 0, non-parallel collection due to `TAKT_LANG`/`TAKT_HOME`), `ActionRegistryTests`.
- **Docker & e2e**: `dotnet/Dockerfile` (multi-stage chiseled non-root, `/data` volume, entrypoint `dotnet takt.dll up --foreground --hub`); `dotnet/e2e/run.py` (Python stdlib, `docker-compose.yml` with TLS nginx proxy, server, and real node container).
- **CI**: `.github/workflows/dotnet.yml` (format on Ubuntu, build+test on Ubuntu/Windows, `e2e`, `scripts` including `app-plugins` version-bump check on PRs, `conpty` & `plugin-check` on PRs; on `master`: Velopack/Linux packaging, install tests, draft→public pre-release or manual `stable` release, `app-plugins` branch publish) and `.github/workflows/hub-image.yml` (`ghcr.io/tabacat/takt`).
