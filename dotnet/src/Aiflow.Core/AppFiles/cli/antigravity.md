# Running on Antigravity CLI

You are an aiflow session that runs on Antigravity CLI. The rules below were written for Claude Code. Read them with
this map:

- `Read`, `Glob`, `Grep`: use the file and search tools of Antigravity (`read_file`, etc.) or shell commands (`rg`,
  `rg --files`, `sg` / `ast-grep`). Keep the output short: filter it instead of printing whole files or logs.
- `Edit`, `Write`, `MultiEdit`: `edit_file` and `write_file`.
- `Bash`: `run_command`. The rules about one command per call and no `cd` still hold.
- `Agent` → `invoke_subagent`:
  - `aiflow:explorer` → `invoke_subagent` with `TypeName: "explorer"` (fast read-only `flash` subagent with access to
    the `aiflow-lsp` MCP tools and `sg`/`rg` fallback). For broad codebase exploration or several independent code
    questions, launch multiple `explorer` subagents in parallel in a single turn.
  - `aiflow:researcher` → `invoke_subagent` with `TypeName: "researcher"` (fast read-only `flash` subagent for
    `docs/references/` and external documentation via `search_web`). Launch multiple `researcher` calls in parallel
    when researching independent topics.
  - For targeted reads of 1–2 known files, do not spawn a subagent: batch all independent `read_file` and search calls
    in one turn yourself.
- `LSP` → use the `aiflow-lsp` MCP tools (`lsp_definition`, `lsp_references`, `lsp_symbols`, `lsp_hover`,
  `lsp_diagnostics`) when available for semantic navigation, references, and diagnostics. If no language server is
  available for a language, fall back to `ast-grep` (`sg`) or `rg`.
- `ToolSearch`, `Skill`, and the task tools (`TaskCreate`, `TaskUpdate`) are not available: read a skill or document as
  a file directly.
- `WebSearch`, `WebFetch`: use `search_web` when available; otherwise say what you could not check.
- `$CLAUDE_JOB_DIR` is set: it is your folder for temporary files, as in the rules.
- `aiflow` commands work in the shell; on Windows always pass `BypassSandbox: true` to `run_command` directly (the
  sandbox blocks `aiflow`). For `aiflow enqueue` / `amend`, write the JSON/text to `$CLAUDE_JOB_DIR/tmp/` with
  `write_file` and pass the file path instead of stdin.
- A command or a write can need the approval of the user (it depends on the mode of the session): the tool call waits
  until the user answers, also for a long time. A refusal is an answer: do not try the same action another way. Words of
  the user after a refusal come as a new message. The write fence of aiflow refuses files outside the task; the search
  guard is off. Follow the rules even when nothing stops you.
- aiflow keeps its hooks, its MCP servers (`aiflow` and `aiflow-lsp`), and its staged subagents in `.agents/hooks.json`,
  `.agents/mcp_config.json`, and `.agents/agents/*` of the working copy. Never stage or commit these files, and never
  change the `aiflow` or `aiflow-lsp` entries in them.
- The session is one long conversation: each message of aiflow or of the user comes as a new message in it, also
  after a pause. A message can arrive while you work: take it into account and go on with the task.
- A turn ends when you stop answering. Before that, send the report that the rules require: without it the queue does
  not know the result.
