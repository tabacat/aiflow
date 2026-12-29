# Takt node ↔ server protocol v2

The contract between a Takt node (a computer with Takt) and takt-server.

A user makes a one-time code in the panel of the server and enters it on the computer. The code proves each side to the
other, so a program between them (a proxy, a CDN, a false server) cannot join in or change the keys. After that both
sides know each other's keys, and every request goes sealed in a session.

What it does not protect from: a program between them still sees the size and the time of the requests and can drop them;
the owner of the server itself reads everything the node sends.

## Files

- `<message>.<kind>.json` — JSON Schema (draft 2020-12) of one message. `kind` is `request`, `response` or the HTTP
  status of a non-200 shape; for `live` it is the side that sends the message, `server` or `node`. `pair-refusal.json`,
  `session-refusal.json` and `error.json` are the refusals. The schemas of the sealed messages describe the plaintext.
- `examples/<schema name>.example.json` (or `.example-<case>.json`) — valid examples of each schema.
- `examples/crypto/vectors.json` — test vectors for everything below: the code, the MACs, the signatures, the keys of a
  session and sealed bodies. `make-vectors.py` beside it makes them without the code of Takt.
- Schemas use only the keywords `type, properties, required, additionalProperties, const, enum,
  pattern, minLength, maxLength, format, items, minItems, contains, title, description, $schema, $id`.
  All objects have `additionalProperties: false`: the schema describes v2 exactly. Clients ignore
  unknown fields in responses; a new field in v2 comes with a schema update. The exceptions are a
  project of `state.request` (and its tasks and events), its `limits` and the `status` and `events` of `live.node`:
  they are objects of the local panel, and v2 fixes only the fields that the schema names.

## Basics

- Paths are under `/node/v2/`. Every request has the header `X-Takt-Protocol: 2` (the server also accepts the legacy
  `X-Aiflow-Protocol` header); otherwise the server answers 426 (`unsupported-protocol.426.json`). Every path under
  `/node/v1/` gets 426 with a text that asks to update Takt.
- Keys of nodes and servers: ECDSA P-256; the public part is SPKI PEM. The id of a key = base64url without `=` of SHA-256
  of the SPKI DER (43 characters). The id of its key is the `node_id` of a node.
- Signatures: ECDSA with SHA-256, base64url without `=` of the DER `SEQUENCE{r,s}`. MACs: HMAC-SHA256, base64url
  without `=`.
- `origin` is `scheme://host[:port]`, no path, no trailing `/`. All times are ISO 8601 UTC, ending with `Z`.
- **Transcript**: the bytes that a MAC or a signature covers. It is a list of texts, each as its length in bytes (4 bytes,
  big endian) and its UTF-8 bytes. The first two are always `aiflow-node-v2` and the label of the message. A status is
  written as decimal digits.

## The code

16 characters of Crockford base32 (`0123456789ABCDEFGHJKMNPQRSTVWXYZ`), 80 random bits, shown as `XXXX-XXXX-XXXX-XXXX`.
When it is read, case, spaces and dashes do not matter, `O` is `0`, `I` and `L` are `1`.

Both sides make two values of the 16 characters with HKDF-SHA256 (salt `aiflow-node-v2`, 32 bytes): info `pairing-id` gives
the pairing id, info `pairing-mac` gives the key of the MACs. Only the pairing id is sent.

A code lives 10 minutes in the memory of the server and pairs one node. At most 10 unused codes live at a time.

## `POST /node/v2/pair`

JSON, `pair.request` → 200 `pair.response`. The transcripts, in the order of their fields:

| label | fields |
| --- | --- |
| `pair-signature` | `pairing_id, origin, public_key, name, plugin_version, nonce` |
| `pair-request` | the same, then `signature` |
| `pair-answer` | the same, then `mac` of the request, `server_key`, `node_id` |
| `pair-refusal` | `pairing_id` … `mac` of the request, HTTP status, `error`, `message` |

- The node writes nothing until the MAC of the answer is right: then its key and the server key together.
- The server answers the same node with the same result for the same code until the code expires (a lost answer).
- 403 `pair-refusal`: `invalid_proof` (wrong MAC or signature: the code is burnt), `wrong_origin` (the code stays valid),
  `code_used` (by another node), `revoked` (this key was revoked; the code stays valid, and the node tries once more with
  a new key). A refusal without a right MAC changes nothing on the node.
- 403 `error` `invalid_code`: the server does not know the code, so there is no MAC.

## `POST /node/v2/session`

JSON, `session.request` → 200 `session.response`. A session lives one hour in the memory of the server.

| label | fields |
| --- | --- |
| `session-request` | `origin`, id of the server key, `node_id`, `ephemeral_key` |
| `session-answer` | the same, then `signature` of the request, `session_id`, `ephemeral_key` of the server, `expires_at` |
| `session-refusal` | the fields of `session-request`, `signature` of the request, HTTP status, `error`, `message` |

- Keys: the raw ECDH secret (X coordinate) of the two ephemeral keys → HKDF-SHA256, salt = SHA-256 of the transcript
  `session-answer`, 32 bytes, info `node-to-server` for the requests and `server-to-node` for the answers.
- `session-refusal`: 403 `revoked`, 404 `unknown_node`, 403 `invalid_signature`. The node stops only for the first two and only
  with a right signature; anything else is an error with retries.

## Sealed requests

Every other request has the headers `X-Takt-Session` (the session id) and `X-Takt-Request` (32 random bytes, base64url:
accepted once in a session; legacy `X-Aiflow-Session` and `X-Aiflow-Request` headers are also accepted). The body and the body of a 200 answer are `application/octet-stream`: `nonce (12 bytes) ‖
ciphertext ‖ tag (16 bytes)`, AES-256-GCM. The associated data is a transcript:

| label | fields |
| --- | --- |
| `sealed-request` | method, path, session id, request id |
| `sealed-answer` | the same, then the HTTP status |

- `PUT /node/v2/state` — `state.request` (gzip inside the plaintext allowed, 10 MB before and after decompression) →
  `accepted.response`. A stale `seq` is ignored. It is sent when the snapshot changed: after a queue pass and at once after
  a change of the groups, a permission and the start or the end of a wait at a limit; and at each heartbeat. A change of
  `limits` that only the clock or a new read with the same use made does not count. The node is online while its last
  request is under 90 s old.
- `POST /node/v2/commands/poll` — `commands-poll.request` (`wait` ≤ 30) → `commands.response`, empty after the wait.
- `POST /node/v2/commands/<id>/result` — `command-result.request` (1 MB) → `accepted.response`.
- `POST /node/v2/files/<id>` — empty → the bytes of an attached file as they are, at most 10 MB; 404 `not_found` (no such
  file for this node, or past its term). See "Files of a message".
- `POST /node/v2/files/<id>/taken` — empty → `accepted.response`, also when the file is gone already.
- Refusals are plain (`error.json`), and the node trusts none of them. 401 `unknown_session` (a restart of the server, the
  end of the session, a revoked node): the node makes a new session and tries once more. 400 `invalid_seal`, 409
  `repeated_request`, 413 `too_large`, 404 `not_found` (no such command for this node), 400 `bad_request`.
- An answer that does not open is an error: the node runs no command of it.

## Commands

- Commands run on the node as the local panel's actions with the origin `remote:<issued_by>`. Only the
  actions in the `action` enum of `commands.response` run; another action of the local panel gets
  `local_only`, an unknown action name or a malformed command gets `bad_command`. A command past
  `expires_at` gets `expired`; a project that is missing or has `"remote": false` gets `unknown_project`.
  `enqueue` takes `value = {title, text}` and answers `{ok, id}`; `get_settings` has no `test_command`.
- `approve` and `retry` with a non-empty string `value` act only on what the user saw: `approve` needs the state
  `plan_review` and `value` = `plan_at` of the task row, `retry` the state `needs_human` and `value` = `stop_at` of the row.
  Otherwise the result is an error with a text, and nothing is done. Both are checked again when a queue pass applies them.
  `approve` with `value` can answer `queued: true`: a queue pass is running, and the next one approves the plan. With `value`
  null there is no such check. A node before this rule ignores `value`; its task rows have neither `plan_at` nor `stop_at`.
- `task`, when given, is one name: not `.` or `..`, no `/`, `\`, `:` or control character. Another value gets
  `bad_command`. Dependencies in `value` can still be `<project>/<id>`.
- `get_project_config` leaves out the options that are changed only on the machine of the project (its commands and
  its rules of approval and merge). `set_project_config` with one of them in `set` or `reset` fails as a whole:
  `data.fields` names the option, nothing is written.
- The result (`data` and `error`) is cleaned like the snapshot directly before each sending, also a stored result
  that is sent again: no path of a project or of the home folder, none of the keys that the snapshot leaves out.
- `open_session`, `open_reviewer` and `open_orchestrator` take `value = {sid, fresh}`, both optional, and open only
  a chat: `{kind: "chat", sid, …}`, or `{kind: "none"}` when the task has no session yet. A session that needs a
  terminal is refused with a text. `session_*` take `value = {sid, …}`; the session must belong to the project.
  `session_unsend` answers without the text of the message.
- In `session_send` and `session_edit` a line `Attached: ~/…` or `Attached: <project>/…` becomes the full path again when
  it is an attached file of a task of the project or of a session. Any other text stays as it is.
- `project_groups` and `allow_limit` are about the whole computer: `project` only names it, and it can be one that is not
  set up. `value` has the fields of the local request with local keys, `task` is null. `project_groups` knows only the
  projects and the groups of the snapshot, and answers `{ok, project_groups}` with the groups as the snapshot has them;
  `allow_limit` answers `{ok, limits}`.
- `run_workflow` starts a GitHub Actions workflow of `manual_workflows` of the project (`value = {path, inputs}`, each input a
  text) on the base branch of the project and answers `{ok, url}`; `url` is null when the node does not know the run. A branch in
  `value` has no effect. Only a node with `manual_workflows` in its state knows the action. The node stores the result "not known,
  check on GitHub" before the start, so a command that is delivered again after a crash never starts a second run.
- While chats through the server are off on the node, `open_*` and `session_*` get `chats_off`.

## Files of a message

`value.files` of `session_send` is a list of at most 20 `{id, name}`. The contents go their own way, so a command, the
database and the audit of the server never have them. The server sends `files` only to a project with `chat_files: true`.

- The node makes all its checks of the action first. Then it asks for each file with `POST /node/v2/files/<id>`. Reading does
  not delete, so a lost answer can be asked for again.
- When it has all files, it saves them, says `taken` for each, and sends the message with one line `Attached: <path>` for each
  file. A `taken` that fails stops nothing: the server also deletes the files when the command is final, and after 30 minutes.
- A file that does not come or has over 10 MB: nothing is saved or sent. All files of a message have 5 minutes, and never
  later than 30 s before `expires_at`.
- The `error` of such a command has the number of the file, never its name or a path: the server keeps it.

## Chats

The node opens one WebSocket, `GET /node/v2/live`, and keeps it open. The request has the headers of a sealed request and,
in place of a body, `X-Takt-Seal` (or legacy `X-Aiflow-Seal`): base64url of an empty body sealed as `sealed-request`. The refusals are those of the
sealed requests; without an upgrade 400 `upgrade_required`.

Each message is one JSON object, `live.server.json` from the server and `live.node.json` from the node. It goes as one binary
message, sealed as a body with the key of its direction. The associated data:

| label | fields |
| --- | --- |
| `sealed-message` | session id, request id, number of the message in its direction, from 0 |

A message that does not open ends the socket, so nothing between the two can add, repeat, drop or reorder a message
unseen. The socket keeps the keys of its session also after the hour of the session.

- The server asks for a history (`history`) or follows a session (`chat` … `chat_end`). It asks only for a project with
  `chats: true` in the last state. The node checks each time that the session belongs to the project, that the project
  is open to the server and that chats are not switched off; else it answers `gone`.
- What the node sends is cleaned like the snapshot. A tool `output` over 256 KB is cut, with a mark. Histories and events
  go in parts of about 1 MB; a message has at most 16 MB, a history at most 64 MB.
- Both sides ping every 20 s. A node that lost its socket connects again after 1, 2, 5, then every 30 s; after a 404 (a
  server without this address) every hour. A new socket of a node replaces its old one. The server then sends each
  open `chat` again with the `seq` of the last event it has, so nothing is lost and nothing comes twice.
- `off` is the last message of a node whose user switched the chats off. A revoked node loses its socket at once.
- The server stores nothing of it. A proxy before the server must pass the headers `Upgrade` and `Connection`.

## Limits

`pair` and `session` are limited (429 `rate_limited`) per client address and per pair of `node_id` and client address.
503 `not_configured`: the server does not know its public address. The protocol version changes only with a new
`/node/vN/` set of rules.
