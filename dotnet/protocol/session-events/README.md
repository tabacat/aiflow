# Session events, format `takt-events/1`

The event log of a session that a holder runs (`runner: "holder"` in `<home>/sessions/hosted/<sid>.json`): one JSON
line per event in `<sid>.jsonl`. The record names the format as `format: "takt-events/1"` (readers also accept legacy `format: "aiflow-events/1"`).

- `event.schema.json`: the JSON Schema of one line.
- `examples/turn.jsonl`: one turn with a tool call, a permission question and its answer, then a breakdown of the context.

Rules for a reader:

- `seq` rises through the whole file, also across restarts of the holder. A reader that follows the log asks for the
  lines after the last `seq` it has (`{"type": "chat", "sub": 1, "sid": "<sid>", "after": <seq>}` in the WebSocket
  `GET /api/live` of the panel, `takt session-events <sid> --follow`).
- A line with an `id` replaces an earlier line with the same `id`: a text that grows, a tool that ends. The history
  (`GET /api/session/<sid>/history`) keeps the last line of each id.
- The tokens of a turn are the sum of its `usage` lines (the last line of each id); a turn counts after its `turn_end`.
- `usage.context` is how full the context is after the step. `usage.window` is the context window of the model, only when
  the agent reports it; a reader takes the window of the last `usage` that has one.
- `context` (always with the id `context`) is a snapshot of what fills the context, written after a turn, and at most once a
  minute during it, by an adapter whose agent tells it or can estimate it. It is not a usage line: it changes neither
  tokens nor cost. Its categories are those that the agent reports. With `estimated: true` the agent told only the total
  (`used`), and the adapter estimated the split from the texts of the context (opencode without a usage route).
  `autocompact_buffer` and `free_space` are the reserve of the agent's own compaction and the free part, not content.
  Keys: `system_prompt`, `system_tools`, `mcp_tools`, `mcp_instructions`, `memory_files`, `skills`, `custom_agents`,
  `messages`, `autocompact_buffer`, `free_space`, and `opencode:<bucket id>`; a reader shows an unknown key by its
  name.
- `system` with the code `compacted` or `compact_failed` is the result of a compaction between turns; no `turn_start` and
  `turn_end` belong to it.
- A field that the reader does not know is ignored. A change that a reader of version 1 cannot ignore is version 2.

## Plugin adapters (`takt-adapter/1`) and declarative ACP (`launch.acp`)

All agent CLIs integrate as CLI plugins (API 1.6–1.8) and run detached sessions in `takt-holder` using one of two harnesses:

- **`harness: "adapter"`** with `launch.adapter_argv` (for example `takt cli-adapter --folder <verDir> --entry <dll>` or a bundled JS script): speaks `takt-adapter/1` JSON lines on stdio (`open`, `send`, `interrupt`, `reply`, `compact`, `rewind`, `context_usage`, `close` -> `opened`, `turn_started`, `part`, `asked`, `answered`, `turn_ended`, `state`, `delivered`, `free`, `reconnecting`, `logged`, `context`, `compacted`, `rewound`, `exited`).
- **`harness: "acp"`** with declarative `launch.acp` (`auth_method`, `steers`, `resumes`, `mode_fallbacks`, `effort_aliases`, `split_effort_suffix`, `prompt_file_threshold`, `advice` regex rules) for standard ACP CLIs.

## Messages that wait

A message of the user (`source: panel`) that comes during a turn waits in the holder until the agent can take it: until the
tools of the step have ended, or until the end of the turn when the agent takes nothing before (ACP agents that do not steer).
Only then it is in the log as a `user` line. During a compaction every message waits for its end.

While a question is open, a message of the user is the custom answer to it. An ask with several `questions` is withdrawn
instead (`answer` with `reply: "cancel"`), and the message goes into the running turn at once, or after the turn when the agent
takes nothing before.

A message with `with_answer: true` (an amendment of the user to the task, `source: queue`) does not close an open question or
permission. It waits for its end, whoever ends it, and also for the end of the next one when the agent has several. Then all
waiting messages go into the running turn, after the answer. An agent that takes nothing in the middle of a turn, and one whose
turn has ended, gets them in the next turn.

- `queued` of the record: the messages that wait, `{ id, text, source, with_answer? }`, in order. What waited in a holder that
  was killed goes to the next one first. A message of the user leaves the list when it is on its way. One `with_answer` leaves
  it only after the agent has accepted it and the `user` line with its id in `messages` is in the log, so a missing id
  never means "on its way". A reader that knows the ids of the log shows none of them twice.
- `dropped` of the record: the ids of `with_answer` messages that a stop of the session removed from `queued` and `pending`
  before the agent got them. Their sender sends them again.
- `pending` of the record: the messages for a holder that starts, `{ id, text, source, with_answer? }`. The record is `running` from the start
  on, so a reader shows them before the log has them. The `user` line of such messages has their ids in `messages`; it is
  written before they leave `pending`, and a reader that knows the ids shows none of them twice.
- `limit_wait` of the record: `{ at, text?, resets_at?, tries, now? }` when the last turn ended at the usage limit. The holder
  puts the user's messages of that turn back into `pending`, before the ones that waited, and ends. When the agent had already
  done a part of the work, they have a `note` that asks it to go on from there. `at` is the time of the error, `text` its
  words, `resets_at` the reset in Unix seconds when the CLI told it, `tries` the attempts in a row. The service sends the
  messages after the reset; after the third attempt only the user does. With `now` they are due at once: the session has
  another model. While another attempt runs, only `at` and `tries` are left; the first turn that ends without that error
  removes the field.
- The command `{ "cmd": "unsend", "id": … }` takes a message of the user (`source: panel`) back; the reply has its `text`. When
  the message is on its way or of another source, the reply is an error.
- The command `{ "cmd": "send_now" }` does not wait: it withdraws an open question or rejects an open permission, and then the
  messages go as after an answer. Without an open ask it stops the running turn, and the messages begin the next one. It is an
  error when no message waits and during a compaction.

## A changed message

The user can change their message after they stopped its answer.

- `edit` of the record: `{ turn, ref }` or null. The holder writes it when a turn ends as `interrupted`, no message waits and
  the turn has a message with the source `panel`. `turn` is the number of that turn, `ref` the agent's own id of the message
  that began it. `ref` is null when the agent cannot forget the message, or when the turn also has a message of the queue.
  The start of any turn clears `edit`; the end of the holder does not.
- While `queued` or `pending` has another message, the turn cannot be changed: that message comes first. Only an earlier edit
  of the same turn does not count; the new edit takes its place.
- A message of `pending` can have `edits` (`{ turn, ref }`): the turn whose place it takes. With a `ref` it is a **rewind**:
  the holder opens the conversation as it was before that message and then sends the new one. Without it, it is a
  **correction**: the agent keeps the old message, and the new one goes after it.
- A message of `pending` can have a `note`: words for the agent only. The agent gets the text, a blank line and the note; the
  log has only the text. With a rewind the service writes there which files the forgotten turn has changed. The holder adds
  the note of a correction itself.
- `turn_start` of the new turn has `replaces` (the number of the old turn) and `rewound`. The lines of the old turn stay in the
  log: with `rewound: true` a reader shows every turn from `replaces` on as the earlier version. Their tokens still count.
- A rewind that fails becomes a correction: the holder sets `ref` to null in `edit` and in the message before it goes on, so a
  later start does not try again, and a `system` line `rewind_failed` tells it.

| Agent | `ref` | The rewind |
| --- | --- | --- |
| Claude Code | the UUID that the holder gave the message | `resume` with `resumeSessionAt`, the entry before it; a new conversation when nothing is before it |
| Codex | the id of the turn | `thread/revert` with `beforeTurnId` after `thread/resume` |
| opencode 1 | the id of the user message | `POST /session/{id}/fork` with `messageID`; the session goes on in the fork. `adapter_state.copied` is the id of its last copied message: nothing up to it is logged again |
| the others | null | |

## The compaction threshold

The record of the session holds the threshold in tokens:

- `window`: the threshold of this session; 0 or absent: `window_default` applies.
- `window_source`: `project` (the launcher wrote `window`) or `session` (the user chose it for this session). A launch or a
  resume does not overwrite a `session` value.
- `window_default`: the threshold of the role from the project settings; `window_setting`: the name of that setting
  (`planner_context`, `designer_context`, `worker_context` or empty).
- `compact`: whether the holder can ask the agent to compact. The holder writes it at its start, and writes false when the
  agent answers that it has no such route.
- `compact_missing`: the agent and its version that gave that answer. `compact` stays false for the next holders until
  `launch.version` (without it `launch.major`) is another one.
- `compacting`: true while a compaction runs; the status is `running` then.

After a `turn_end` with the reason `stop`, when the last `usage.context` of the turn reached the threshold, the holder asks
the agent to compact once. A message that comes meanwhile waits and starts the next turn.

## The model

- `model`, `effort`: what the next launch of the session runs on; empty: the default of the CLI.
- `model_source`: `project` or absent (the launcher takes both from the project settings and the task) or `session` (the
  user chose them for this session). A launch or a resume does not overwrite a `session` choice, also an empty one.

A holder keeps the model that it started with. To change it, the service closes an idle holder (`close` with `if_idle`),
writes the record, and the next message starts a holder that resumes the same conversation.

## A chat from another CLI

The user can move a chat to another CLI between turns. It goes on in a new session there, and the old one is `stopped`: no
CLI reads the conversation of another one.

- `previous` of the new record: the old session, whose events a reader shows above its own.
- `handover` of the new record: `{ from, path }`, the sid of the old session and the file with the conversation as text
  (`conversation.md` in the job folder of the new session). The new session starts with its first message, whoever sends it:
  the service puts the end of that text (60,000 characters at most) and the path into the `note` of this message.
- The service removes `handover` before the next start after the agent has answered. Until then (the start failed, the turn
  ended without a word) each start carries the text again. The holder does not read the field.

## The launch

The service writes `launch` into the record, the holder reads it: `serve_argv`, `cwd` and `env` start the agent,
`version` (when present) is the full version text of the CLI for the errors, and `harness` picks one of the two
supported holder adapters:

- `adapter`: the holder starts `launch.adapter_argv` and communicates over `aiflow-adapter/1` JSON lines on stdio.
  CLI plugins (`CliClaude`, `CliOpencode`, `CliCodex`, `CliCursor`, `CliAntigravity`, `CliPi`) use this harness to
  translate their CLI protocol into the unified event log, permission/question asks, token usage, context breakdowns,
  compaction, rewind, and `adapter_state` (such as `rate_limits` or `totals`).
- `acp`: `launch.serve_argv` is an agent that speaks the Agent Client Protocol v1 on stdio (for example `qwen --acp …`)
  configured declaratively by `launch.acp` (`auth_method`, `steers`, `resumes`, `mode_fallbacks`, `effort_aliases`,
  `split_effort_suffix`, `prompt_file_threshold`, `advice`). `launch.preface` (when present) goes before the first prompt
  of a new conversation, and `launch.prompt_dir` is the folder for long prompts spilled to a file; the log keeps the user's
  own words without both. `thread_id` is the ACP `sessionId`; a restarted holder continues it with `session/load` or
  `session/resume` (replayed updates are not logged), and sets `launch.mode`, `launch.model`, and `launch.effort` via
  `session/set_mode` / `session/set_config_option`.

Records of an older aiflow can have legacy harnesses (`opencode`, `codex`, `claude`, `antigravity`). Their logs are in
`aiflow-events/1` and stay readable; the next message writes a new `launch` from the installed CLI plugin and resumes
`thread_id`.

How the declarative ACP adapter writes its events:

- One `session/prompt` is one turn. Its stop reason ends it: `end_turn` is `stop`, `cancelled` is `interrupted`;
  `refusal`, `max_tokens` and `max_turn_requests` are `stop` after a `system` line (`stop_<reason>`); an error of the
  request is `error` with its message. A message during a turn waits and is the next prompt, unless `launch.acp.steers`
  is true, in which case it is sent into the running turn and the turn ends when every prompt has its response.
- The message and thought chunks are `text` and `reasoning`, written whole when something else follows them.
- `tool_call` and `tool_call_update` are one `tool` (`<turn>:<toolCallId>`): `name` is the ACP kind (`read`, `edit`,
  `execute`, …), `title` the ACP title, `diff` comes from the diff content. The output of a running tool is written
  with its end.
- `plan` updates are `plan`: the whole list of steps, with the fixed id `plan`.
- `usage_update` and `PromptResponse.usage` write one `usage` line per turn (`<turn>:usage`, replaced as the turn goes):
  `context` is `used`, `window` is `size` (when positive), and `cost` is the cost of this turn (the last session total
  is in `adapter_state.cost`). Token counts come from `PromptResponse.usage`, normalized so `input` includes `cache_read`
  and `output` excludes `reasoning`.
- `session/request_permission` is `ask` `permission`. Several at once are asked one after another. ACP has no words for
  a refusal: a text reply to a permission rejects it and becomes the next prompt (or a prompt into the same turn when
  `steers` is true). An interrupt answers what waits with `cancelled`. An ask that is still open when its turn ends gets
  an `answer` with the reply `cancel`.
- `resume_unsupported` (`system`): the agent cannot load the earlier conversation; a new one started.
  `message_not_delivered` (`system`): the session ended while a message still waited for the end of the turn, or the
  agent refused a message into the running turn.

`takt-holder once --launch <launch.json> --log <events.jsonl>` runs one turn of any harness (`adapter` or `acp`) with
the prompt from stdin and no record or channel: it writes the events to `--log`, declines every ask, prints the last
`text` of the turn and exits non-zero when the turn fails. One-shot reviewers (such as `CliCodex`) run this way.

## The holder channel, protocol 1

A named pipe (Windows) or a Unix socket `takt-holder-<sid>`, for the current user only; the record has its path in
`holder.channel` and a token in `holder.token`. JSON lines; each command gets one reply `{"ok": true}` or
`{"ok": false, "error": "…"}`.

1. `{"cmd": "hello", "protocol": 1, "token": "<holder.token>"}` first.
2. `{"cmd": "send", "text": "…", "source": "queue" | "panel"}`: a message; during a turn the agent gets it in the turn
   (Qwen Code and Cursor CLI: after the turn; the `user` event is written when the message goes in). With
   `"edits": {"turn": 4}` it is a correction of the stopped turn 4: the holder refuses it (`"busy": true`) unless it is idle
   and its `edit` has this turn. A rewind never goes over the channel, it needs a new holder. With `"with_answer": true` and
   `"id": "…"` the message leaves an open ask open. The reply has `"held": true` when the agent has not accepted it yet: it
   waits in `queued` of the record under this id. A holder that does not know these fields closes the ask and replies
   without `held`.
3. `{"cmd": "answer", "ask_id": "…", "reply": "once" | "always" | "reject" | ["<label>", …], "text": "…"}`.
   For an ask with several `questions` the list has one entry per question, the choices of one joined with `, `. An empty
   entry is a question that the user skipped; an empty list skips a single question.
4. `{"cmd": "interrupt"}`: stops the turn; the session waits for the next message.
5. `{"cmd": "status"}`: the state of the holder.
6. `{"cmd": "close"}`: stops the agent's server and the holder. With `"if_idle": true` a holder with a turn, a question, a
   compaction or a waiting message refuses (`"busy": true` in the reply) and goes on; after it agrees it takes no more
   messages. `"why": "…"` is the text of the `holder_end` line.
7. `{"cmd": "window", "tokens": 200000}`: sets the compaction threshold of this session; it applies from the next turn end.
   An error when the adapter cannot compact, and from a holder that does not know the command yet.
8. `{"cmd": "unsend", "id": "…"}` and `{"cmd": "send_now"}`: see "Messages that wait". A holder that does not know `send_now`
   replies with an error that begins with `unknown command`; the service then sends `interrupt`.
