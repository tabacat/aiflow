import { spawn } from "node:child_process";
import type { Server } from "./adapter";
import { mergeEnv } from "./env";
import { killTree } from "./server";

/** Where a line-oriented stdio connection writes its lines and how it reads lines from the peer. */
export interface Wire {
  write(line: string): void;
  /** Called with each line the peer writes. */
  onLine(handler: (line: string) => void): void;
}

/** Splits a stream of text chunks into lines. */
export function lines(handler: (line: string) => void): (chunk: Buffer | string) => void {
  let buffer = "";
  return (chunk) => {
    buffer += typeof chunk === "string" ? chunk : chunk.toString("utf8");
    let nl = buffer.indexOf("\n");
    while (nl >= 0) {
      handler(buffer.slice(0, nl).replace(/\r$/, ""));
      buffer = buffer.slice(nl + 1);
      nl = buffer.indexOf("\n");
    }
  };
}

/**
 * Starts an agent that speaks JSON lines on its stdin and stdout; the caller puts its protocol on `wire`. The agent is
 * ready as soon as it runs; its stderr is kept as the tail of the exit message. `onClosed` is called with the reason
 * when nothing can be sent to it any more.
 */
export function startLines(
  argv: string[],
  cwd: string,
  env: Record<string, string> | undefined,
  onClosed: (error: Error) => void = () => {},
): Server & { wire: Wire } {
  if (!argv.length) {
    throw new Error("launch.serve_argv is empty");
  }
  const child = spawn(argv[0], argv.slice(1), {
    cwd,
    env: mergeEnv(process.env, env),
    stdio: ["pipe", "pipe", "pipe"],
    windowsHide: true,
  });
  let tail = "";
  child.stderr?.on("data", (chunk: Buffer) => {
    tail = (tail + chunk.toString("utf8")).slice(-8000);
  });
  const handlers: ((line: string) => void)[] = [];
  // the stream decodes: a chunk can end in the middle of a character
  child.stdout?.setEncoding("utf8");
  child.stdout?.on(
    "data",
    lines((line) => {
      for (const h of handlers) {
        h(line);
      }
    }),
  );
  const wire: Wire = {
    write: (line) => {
      child.stdin?.write(line);
    },
    onLine: (h) => handlers.push(h),
  };
  child.stdin?.on("error", (e) => onClosed(e));
  const exited = new Promise<{ code: number | null; tail: string }>((resolve) => {
    child.on("exit", (code) => {
      const last = tail.trim().split("\n").slice(-20).join("\n");
      onClosed(new Error(`the server exited (code ${code})${last ? `: ${last.slice(-500)}` : ""}`));
      resolve({ code, tail: last });
    });
    child.on("error", (e) => {
      tail += `\n${String(e)}`;
      onClosed(e);
      resolve({ code: -1, tail: tail.trim() });
    });
  });
  return { url: "", password: null, pid: child.pid ?? 0, exited, kill: () => killTree(child.pid ?? 0), wire };
}
