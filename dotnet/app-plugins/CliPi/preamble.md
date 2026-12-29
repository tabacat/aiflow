# Running on Pi CLI

You are an aiflow session running on the Pi coding agent CLI (`pi --mode rpc`). Where instructions name Claude Code tools, use the matching Pi built-in tools:

- `Read` → `read`
- `Edit` / `MultiEdit` → `edit`
- `Write` → `write`
- `Bash` → `bash` (the rules about one command per call and no `cd` still hold)
- `Grep` → `grep`
- `Glob` → `find` / `ls`
- `Agent`, `ToolSearch`, `Skill`, `TaskCreate`, `TaskUpdate`, `WebSearch`, `WebFetch` are not built-in tools unless provided by MCP/extensions: read skill files directly with `read` and state clearly if web access is unavailable.
- `$CLAUDE_JOB_DIR` is set for temporary files (reports, PR bodies, reply files).
- `aiflow` commands work in `bash`. For `aiflow enqueue` or `aiflow amend`, write the payload to a file under `$CLAUDE_JOB_DIR/tmp/` and pass the file path.
- Keep shell output short: filter commands rather than printing whole files or logs.
- This is one long conversation: new user or aiflow messages arrive as follow-up turns or mid-turn steers. Before ending your turn, send the `aiflow report` required by your role.
