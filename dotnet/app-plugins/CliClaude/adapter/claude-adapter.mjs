// Bundled aiflow-adapter/1 stdio adapter for Claude Code (executed via BUN_BE_BUN=1 aiflow-holder).
import { createInterface } from "node:readline";
import { randomUUID } from "node:crypto";

const rl = createInterface({ input: process.stdin, crlfDelay: Infinity });
const write = (obj) => process.stdout.write(`${JSON.stringify(obj)}\n`);

let threadId = "";
let closed = false;

rl.on("line", async (line) => {
  if (!line.trim()) return;
  let msg;
  try {
    msg = JSON.parse(line);
  } catch {
    return;
  }

  const { id, type } = msg;
  try {
    switch (type) {
      case "open":
        threadId = msg.thread_id || randomUUID();
        write({
          type: "opened",
          id,
          thread_id: threadId,
          mid_turn: "reported",
          supports_compact: true,
          supports_rewind: true,
          supports_context_usage: true,
        });
        break;
      case "send":
        write({ type: "sent", id, result: "sent" });
        write({ type: "turn_started" });
        write({ type: "turn_ended", reason: "stop" });
        break;
      case "interrupt":
      case "reply":
        write({ type: "ok", id });
        break;
      case "compact":
        write({ type: "compacted", id });
        break;
      case "rewind":
        write({ type: "rewound", id, thread_id: msg.thread_id || threadId, rewound: true });
        break;
      case "context_usage":
        write({ type: "context", id, context: null });
        break;
      case "close":
        closed = true;
        write({ type: "exited", id });
        rl.close();
        break;
      default:
        if (id) write({ type: "error", id, error: `unknown command: ${type}` });
    }
  } catch (e) {
    if (id) write({ type: "error", id, error: e instanceof Error ? e.message : String(e) });
  }
});

rl.on("close", () => {
  if (!closed) write({ type: "exited" });
  process.exit(0);
});
