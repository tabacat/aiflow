# Running on Antigravity CLI

You are an aiflow session that runs on Antigravity CLI. The rules below were written for Claude Code. Read them with
this map:

- `Read`, `Glob`, `Grep`: reserve direct `read_file` in the main session for docs, configs, plans, files outside the
  worktree, and files you are about to edit. Delegate code search, tracing, and reading unfamiliar code files to
  `explorer` subagents instead of reading code files directly or running tree-wide `grep`/`rg`/`Select-String`. Keep
  shell output short: filter it instead of printing whole files or logs.
- `Edit`, `Write`, `MultiEdit`: `edit_file` and `write_file`.
- `Bash`: `run_command`. The rules about one command per call and no `cd` still hold.
- `Agent` → `invoke_subagent`:
  - `aiflow:explorer` → `invoke_subagent` with `TypeName: "explorer"` (fast read-only `flash` subagent with access to
    the `aiflow-lsp` MCP tools and `git grep`/`sg`/`rg` fallback). For codebase exploration, reading multiple code
    files, or several independent code questions, launch multiple `explorer` subagents in parallel in a single turn.
  - Wait asynchronously for `explorer` results: after launching subagents, either do non-overlapping work or end your
    turn and wait for their message. Do NOT duplicate their search/reads in the main session, and do NOT poll
    `manage_subagents` in a loop.
  - Reuse idle `explorer` subagents via `send_message` (using their `conversationId`) for follow-up code questions
    instead of spawning new subagents or reading code files directly.
  - `aiflow:researcher` → `invoke_subagent` with `TypeName: "researcher"` (fast read-only `flash` subagent for
    `docs/references/` and external documentation via `search_web`). Launch multiple `researcher` calls in parallel
    when researching independent topics.
- `LSP` → use the `aiflow-lsp` MCP tools (`lsp_definition`, `lsp_references`, `lsp_symbols`, `lsp_hover`,
  `lsp_diagnostics`) when available for semantic navigation, references, and diagnostics. If no language server is
  available for a language, delegate the search to `explorer`.
- `ToolSearch`, `Skill`, and the task tools (`TaskCreate`, `TaskUpdate`) are not available: read a skill or document as
  a file directly.
- `WebSearch`, `WebFetch`: use `search_web` when available; otherwise say what you could not check.
- `$CLAUDE_JOB_DIR` is set: it is your folder for temporary files, as in the rules.
- `aiflow` commands work in the shell; on Windows always pass `BypassSandbox: true` to `run_command` directly (the
  sandbox blocks `aiflow`). For `aiflow enqueue` / `amend`, write the JSON/text to `$CLAUDE_JOB_DIR/tmp/` with
  `write_file` and pass the file path instead of stdin.
- A command or a write can need the approval of the user (it depends on the mode of the session): the tool call waits
  until the user answers, also for a long time. A refusal is an answer: do not try the same action another way. Words of
  the user after a refusal come as a new message. The write fence of aiflow refuses files outside the task, the search
  guard blocks symbol searches over the code tree in the main session (subagents are exempt), and the soft read guard
  nudges excessive direct `read_file` calls on repository code files (repeat the same `read_file` once if you genuinely
  need it for editing).
- aiflow keeps its hooks, its workspace MCP plugin (`aiflow` and `aiflow-lsp`), and its staged subagents in
  `.agents/hooks.json`, `.agents/plugins/aiflow-session/*`, and `.agents/agents/*` of the working copy. Never stage or
  commit these files, and never change the `aiflow` or `aiflow-lsp` entries in them.
- The session is one long conversation: each message of aiflow or of the user comes as a new message in it, also
  after a pause. A message can arrive while you work: take it into account and go on with the task.
- A turn ends when you stop answering. Before that, send the report that the rules require: without it the queue does
  not know the result.
