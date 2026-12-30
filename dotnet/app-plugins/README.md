# App plugins of this repository

Plugins of the aiflow app, written like those of any other author: only with the public contracts
([docs/plugins.md](../../docs/plugins.md)). The app does not contain them — all agent CLI integrations (`CliClaude`,
`CliOpencode`, `CliCodex`, `CliQwen`, `CliCursor`, `CliAntigravity`, `CliPi`) live here as plugins (API 1.6–1.8) rather
than being built into the core app. A user adds the source `github:tabacat/claude-plugins@app-plugins` in Settings →
Plugins and installs what is needed.

| Folder | Plugin |
| --- | --- |
| `CliAntigravity` | Antigravity CLI integration (pure-C# ACP adapter, workspace staging, hooks, plugin harness, and dual-group usage limits) |
| `CliClaude` | Claude Code integration (`@anthropic-ai/claude-agent-sdk` adapter via `BUN_BE_BUN=1 aiflow-holder`, trust check, Claude Code & Desktop harnesses, usage limits) |
| `CliCodex` | Codex CLI integration (pure-C# JSON-RPC 2.0 `app-server` adapter, one-shot reviews, `apply_patch` hooks, plugin harness, and account rate limits) |
| `CliCursor` | Cursor CLI integration (pure-C# ACP adapter with `cursor/*` extensions, prompt spill, and `.cursor/cli.json` lifecycle) |
| `CliOpencode` | opencode integration (pure-C# v1/v2 HTTP+SSE adapter, holder reviews, plugin & MCP harness, and opencode Go usage limits) |
| `CliPi` | Pi coding agent CLI integration (`pi --mode rpc`: managed sessions, isolated read-only reviews, hooks extension, and manual harness) |
| `CliQwen` | Qwen Code CLI integration (declarative ACP sessions, holder reviews, hooks, and extension installation) |
| `RecurringTasks` | records with a project, a text and a schedule; each due record queues a usual task or starts an agent of a plugin |

This is not [`/plugins`](../../plugins): that is the aiflow plugin for the agent CLIs.

`Contracts.props` stands for the NuGet package `Aiflow.Plugin.Sdk`: it gives the contracts of this commit to the compiler
only. An author outside this repository has the package in its place.

## A change

1. Raise `version` in `plugin.json` when a file of the plugin changes. A published version never changes: a pull request that
   changes a plugin and keeps a published version fails in the job `scripts`. Raise it also when the package changes from
   outside its folder, for example with a new version of a library in `Directory.Packages.props`: CI does not see that.
2. Raise `api` when the plugin uses something new of the contracts: an older aiflow then does not offer this version.
3. Check it:

   ```
   dotnet test dotnet/tests/RecurringTasks.Tests
   dotnet build dotnet/app-plugins/RecurringTasks
   dotnet run --project dotnet/src/Aiflow -- --check-plugin dotnet/app-plugins/RecurringTasks/bin/Debug/net10.0
   ```

   For a look at the page add the full path of the output folder as a source in Settings → Plugins.

After the merge to `master` and all checks the job `app-plugins` builds each version that is not published yet and adds its
package to the branch `app-plugins` ([app-plugins.sh](../../.github/scripts/app-plugins.sh)).

## A new plugin

A folder here with a project that imports `Contracts.props`, and `plugin.json` in it; the project and its tests go into
`Aiflow.slnx`. The scripts of CI find the folder themselves.
