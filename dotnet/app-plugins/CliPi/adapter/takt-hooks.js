// Bundled Pi extension loaded via `-e` in managed Takt sessions.
// Bridges Pi `tool_call` events to `takt hook search-guard|message-guard --cli pi`.
import { spawnSync } from "node:child_process";

function runHook(hookName, payload) {
  const exe = process.env.TAKT_EXE || process.env.AIFLOW_EXE || "takt";
  const result = spawnSync(exe, ["hook", hookName, "--cli", "pi"], {
    input: JSON.stringify(payload),
    encoding: "utf8",
    windowsHide: true,
    timeout: 10000,
  });

  if (result.error || !result.stdout) {
    return null;
  }

  const trimmed = result.stdout.trim();
  if (!trimmed) {
    return null;
  }

  try {
    const parsed = JSON.parse(trimmed);
    if (parsed && parsed.block === true) {
      return {
        block: true,
        reason: typeof parsed.reason === "string" && parsed.reason
          ? parsed.reason
          : "Blocked by Takt hook.",
      };
    }
    const hso = parsed && parsed.hookSpecificOutput;
    if (hso && hso.permissionDecision === "deny") {
      return {
        block: true,
        reason: typeof hso.permissionDecisionReason === "string" && hso.permissionDecisionReason
          ? hso.permissionDecisionReason
          : "Blocked by Takt hook.",
      };
    }
  } catch {
    // Ignore malformed hook output to avoid breaking the session.
  }
  return null;
}

export default function taktHooksExtension(pi) {
  if (!pi || typeof pi.on !== "function") {
    return;
  }

  pi.on("tool_call", (event, ctx) => {
    const sessionId = process.env.TAKT_SESSION || process.env.AIFLOW_SESSION;
    if (!sessionId) {
      return undefined;
    }

    const toolName = (event && (event.toolName || event.tool_name || event.name)) || "";
    const toolInput = (event && (event.input || event.tool_input || event.args)) || {};
    const cwd = (ctx && ctx.cwd) || process.cwd();

    const payload = {
      session_id: sessionId,
      tool_name: toolName,
      tool_input: toolInput,
      cwd,
    };

    const searchDecision = runHook("search-guard", payload);
    if (searchDecision && searchDecision.block) {
      return searchDecision;
    }

    if (toolName === "SendMessage" || toolName === "send_message") {
      const msgDecision = runHook("message-guard", payload);
      if (msgDecision && msgDecision.block) {
        return msgDecision;
      }
    }

    return undefined;
  });
}
