// Manual Pi harness extension installed into `<agentDir>/extensions/aiflow.js`.
// Fast-exits immediately when running inside a managed aiflow session (`AIFLOW_SESSION` set).
import { spawnSync } from "node:child_process";

export default function aiflowManualExtension(pi) {
  if (process.env.AIFLOW_SESSION) {
    return;
  }
  if (!pi || typeof pi.on !== "function") {
    return;
  }

  pi.on("tool_call", (event, ctx) => {
    if (process.env.AIFLOW_SESSION) {
      return undefined;
    }

    const exe = process.env.AIFLOW_EXE || "aiflow";
    const toolName = (event && (event.toolName || event.tool_name || event.name)) || "";
    const toolInput = (event && (event.input || event.tool_input || event.args)) || {};
    const cwd = (ctx && ctx.cwd) || process.cwd();

    const result = spawnSync(exe, ["hook", "search-guard", "--cli", "pi", "--plugin"], {
      input: JSON.stringify({
        tool_name: toolName,
        tool_input: toolInput,
        cwd,
      }),
      encoding: "utf8",
      windowsHide: true,
      timeout: 10000,
    });

    if (result.error || !result.stdout) {
      return undefined;
    }

    const trimmed = result.stdout.trim();
    if (!trimmed) {
      return undefined;
    }

    try {
      const parsed = JSON.parse(trimmed);
      if (parsed && parsed.block === true) {
        return {
          block: true,
          reason: typeof parsed.reason === "string" && parsed.reason
            ? parsed.reason
            : "Blocked by aiflow plugin hook.",
        };
      }
      const hso = parsed && parsed.hookSpecificOutput;
      if (hso && hso.permissionDecision === "deny") {
        return {
          block: true,
          reason: typeof hso.permissionDecisionReason === "string" && hso.permissionDecisionReason
            ? hso.permissionDecisionReason
            : "Blocked by aiflow plugin hook.",
        };
      }
    } catch {
      // Ignore malformed output.
    }
    return undefined;
  });
}
