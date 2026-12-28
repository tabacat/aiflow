import { type AcpDialect, obj } from "./acp";
import type { Launch } from "./record";

const AllowedSubcommands = new Set([
  "status",
  "search",
  "projects",
  "doctor",
  "stats",
  "intake-rules",
  "enqueue",
  "after",
  "cancel",
  "amend",
  "attach",
  "auto-approve",
  "model",
  "hold",
  "unhold",
  "pause",
  "resume",
  "retry",
  "fix-base",
  "tick",
  "report",
  "start-pr",
  "review",
  "reply",
  "ui",
  "up",
  "session-events",
  "notify",
  "--version",
  "-h",
  "--help",
]);

/**
 * Antigravity CLI (`agy acp`): a prompt during a turn steers it, a known session resumes without a replay, and the mode,
 * the model and the effort are settings of the session (its command line has no flags for them).
 */
export function antigravity(): AcpDialect {
  return {
    name: "Antigravity CLI",
    loginHint: "run `agy acp --login` in a terminal",
    // its login methods can open a browser: only the person starts them
    authMethod: () => null,
    steers: true,
    resumes: true,
    settings: ({ mode, model, effort }) => ({
      mode,
      modeFallbacks: { auto: ["accept-edits", "default"] },
      model,
      effort,
      names: { xhigh: ["extra", "extra high"] },
      splitEffortSuffix: true,
    }),
    advice: (error) =>
      /trust/i.test(error) ? "open this folder once in `agy` in a terminal and confirm that you trust it" : null,
    allowPermission: (tool, launch) => allowAiflowPermission(tool.input, launch),
  };
}

interface Token {
  raw: string;
  value: string;
  quoted: boolean;
}

function commandOf(input: unknown): string | null {
  const data = obj(input);
  for (const key of ["CommandLine", "commandLine", "command"]) {
    const value = data[key];
    if (typeof value === "string") {
      return value;
    }
  }
  return null;
}

function parseSegments(command: string): Token[][] | null {
  if (!command || /[\0\r\n]/.test(command)) {
    return null;
  }
  const segments: Token[][] = [];
  let tokens: Token[] = [];
  let quote: "" | "'" | '"' = "";
  let curRaw = "";
  let curVal = "";
  let curQuoted = false;
  let inToken = false;

  const flush = () => {
    if (!inToken) {
      return;
    }
    tokens.push({ raw: curRaw, value: curVal, quoted: curQuoted });
    curRaw = "";
    curVal = "";
    curQuoted = false;
    inToken = false;
  };

  for (let i = 0; i < command.length; i++) {
    const ch = command[i];
    if (quote === "'") {
      curRaw += ch;
      if (ch === "'") {
        quote = "";
      } else {
        curVal += ch;
      }
      continue;
    }
    if (quote === '"') {
      if (ch === "`" || (ch === "$" && (command[i + 1] === "(" || command[i + 1] === "{"))) {
        return null;
      }
      curRaw += ch;
      if (ch === '"') {
        quote = "";
      } else {
        curVal += ch;
      }
      continue;
    }
    if (ch === "`" || ch === "|" || ch === "&" || ch === ">" || ch === "<" || ch === "(" || ch === ")" || ch === "{" || ch === "}") {
      return null;
    }
    if (ch === "$" && (command[i + 1] === "(" || command[i + 1] === "{")) {
      return null;
    }
    if (ch === ";") {
      flush();
      if (tokens.length === 0) {
        return null;
      }
      segments.push(tokens);
      tokens = [];
      continue;
    }
    if (/\s/.test(ch)) {
      flush();
      continue;
    }
    if (ch === "'" || ch === '"') {
      inToken = true;
      curQuoted = true;
      curRaw += ch;
      quote = ch;
      continue;
    }
    inToken = true;
    curRaw += ch;
    curVal += ch;
  }

  if (quote !== "") {
    return null;
  }
  flush();
  if (tokens.length === 0) {
    return null;
  }
  segments.push(tokens);
  return segments;
}

function isLeadingCd(tokens: Token[]): boolean {
  if (tokens.length !== 2) {
    return false;
  }
  const [cmd, arg] = tokens;
  if (cmd.quoted) {
    return false;
  }
  const lower = cmd.value.toLowerCase();
  return (lower === "cd" || lower === "set-location") && arg.value.length > 0 && !arg.value.startsWith("-");
}

function isAiflowExe(token: Token, aiflowExe: string | null | undefined): boolean {
  if (!token.quoted) {
    const lower = token.value.toLowerCase();
    if (lower === "aiflow" || lower === "aiflow.exe") {
      return true;
    }
  }
  return !!aiflowExe && token.value.toLowerCase() === aiflowExe.toLowerCase();
}

function isFlagPrefix(token: Token, longFlags: string[]): boolean {
  const lower = token.value.toLowerCase();
  const eq = lower.indexOf("=");
  const name = eq >= 0 ? lower.slice(0, eq) : lower;
  return name.startsWith("--") && name.length >= 3 && longFlags.some((f) => f.startsWith(name));
}

function isAllowedAiflowSegment(tokens: Token[], aiflowExe: string | null | undefined): boolean {
  if (tokens.length < 2) {
    return false;
  }
  const [exe, sub, ...rest] = tokens;
  if (!isAiflowExe(exe, aiflowExe) || sub.quoted) {
    return false;
  }
  const name = sub.value.toLowerCase();
  if (!AllowedSubcommands.has(name)) {
    return false;
  }
  if (name === "ui") {
    return (
      rest.some((t) => !t.quoted && t.value.toLowerCase() === "--detach") &&
      !rest.some((t) => isFlagPrefix(t, ["--demo", "--scenario", "--port"]))
    );
  }
  if (name === "up") {
    return !rest.some((t) => isFlagPrefix(t, ["--hub", "--foreground"]));
  }
  return true;
}

/**
 * Whether an Antigravity `run_command` permission request is a safe `aiflow` invocation that the holder may approve
 * once without prompting the user.
 */
export function allowAiflowPermission(input: unknown, launch: Launch): boolean {
  if (!launch.auto_approve_aiflow) {
    return false;
  }
  const command = commandOf(input);
  if (!command) {
    return false;
  }
  const segments = parseSegments(command);
  if (!segments) {
    return false;
  }
  const start = segments.length > 1 && isLeadingCd(segments[0]) ? 1 : 0;
  for (let i = start; i < segments.length; i++) {
    if (!isAllowedAiflowSegment(segments[i], launch.aiflow_exe)) {
      return false;
    }
  }
  return true;
}
