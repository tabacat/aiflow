import { expect, test } from "bun:test";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import net from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { alive } from "../src/lock";
import type { SessionRecord } from "../src/record";
import { until } from "./helpers";

// a fake aiflow-adapter/1 process that also writes lines that are not JSON: the holder repeats each on its stderr
const Agent = `
  let buf = "";
  const out = (m) => process.stdout.write("noise\\n" + JSON.stringify(m) + "\\n");
  process.stdin.on("data", (d) => {
    buf += d;
    for (let nl = buf.indexOf("\\n"); nl >= 0; nl = buf.indexOf("\\n")) {
      const m = JSON.parse(buf.slice(0, nl));
      buf = buf.slice(nl + 1);
      if (m.type === "open") out({ type: "opened", id: m.id, thread_id: "thr_1", mid_turn: "never" });
      if (m.type === "send") {
        out({ type: "sent", id: m.id, result: "sent" });
        out({ type: "turn_started" });
        out({ type: "part", event: { kind: "text", id: "a1", text: "answer to: " + m.text } });
        out({ type: "turn_ended", reason: "stop" });
      }
      if (m.type === "close") {
        out({ type: "closed", id: m.id });
        process.exit(0);
      }
    }
  });
  process.stdin.on("end", () => process.exit(0));
`;

// the service: it starts the holder with pipes, reads a little and ends without it
const Service = `
  const { spawn } = require("node:child_process");
  const holder = spawn(process.execPath, process.argv.slice(2), { detached: true, windowsHide: true, stdio: ["ignore", "pipe", "pipe"] });
  holder.stderr.once("data", () => process.stdout.write("heard\\n"));
  process.stdin.once("data", () => process.exit(0));
`;

/** One command over the channel of a holder. */
function command(record: SessionRecord, message: Record<string, unknown>): Promise<unknown> {
  return new Promise((resolve, reject) => {
    const socket = net.connect(record.holder?.channel ?? "");
    let text = "";
    socket.setEncoding("utf8");
    socket.on("error", reject);
    socket.on("data", (chunk: string) => {
      text += chunk;
      const lines = text.split("\n");
      if (lines.length > 2) {
        socket.end();
        resolve(JSON.parse(lines[1]));
      }
    });
    socket.write(`${JSON.stringify({ cmd: "hello", protocol: 1, token: record.holder?.token })}\n${JSON.stringify(message)}\n`);
  });
}

test("a holder goes on when the service that reads its output is gone", async () => {
  const home = mkdtempSync(join(tmpdir(), "aiflow-holder-main-"));
  const dir = join(home, "sessions", "hosted");
  mkdirSync(dir, { recursive: true });
  const sid = `adapter-${crypto.randomUUID().slice(0, 8)}`;
  const agent = join(home, "agent.js");
  const service = join(home, "service.js");
  writeFileSync(agent, Agent);
  writeFileSync(service, Service);
  const launch = { harness: "adapter", adapter_argv: [process.execPath, agent], cwd: home, env: {}, idle_minutes: 1 };
  writeFileSync(join(dir, `${sid}.json`), JSON.stringify({ sid, tool: "adapter", thread_id: null, status: "idle", cwd: home, launch }));
  const record = () => JSON.parse(readFileSync(join(dir, `${sid}.json`), "utf8")) as SessionRecord;
  const log = () => readFileSync(join(dir, `${sid}.jsonl`), "utf8");

  const main = join(import.meta.dir, "..", "src", "main.ts");
  let pid = 0;
  try {
    const parent = Bun.spawn([process.execPath, service, main, "--home", home, "--sid", sid], { stdin: "pipe", stdout: "pipe", stderr: "inherit" });
    await until(() => Boolean(record().holder), 15_000);
    pid = record().holder?.pid ?? 0;
    parent.stdin.write("end\n");
    parent.stdin.flush();
    expect(await parent.exited).toBe(0);
    expect(await new Response(parent.stdout).text()).toBe("heard\n");

    for (const text of ["one", "two"]) {
      expect(await command(record(), { cmd: "send", text })).toEqual({ ok: true });
      await until(() => log().includes(`answer to: ${text}`) && record().status === "idle", 15_000);
    }
    expect(alive(pid)).toBe(true);

    await command(record(), { cmd: "close" });
    await until(() => !alive(pid), 15_000);
  } finally {
    if (pid > 0 && alive(pid)) {
      try {
        process.kill(pid);
      } catch {}
    }
    rmSync(home, { recursive: true, force: true });
  }
}, 60_000);
