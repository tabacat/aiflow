import { describe, expect, test } from "bun:test";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import type { Server, Sink } from "../src/adapter";
import { declarativeAcp } from "../src/acp-declarative";
import { Holder, runOnce } from "../src/holder";
import { type Launch, RecordStore } from "../src/record";
import { StdioAdapter } from "../src/stdio-adapter";
import type { Wire } from "../src/stdio";
import { until } from "./helpers";

function makeFakeServer(): {
  server: Server & { wire: Wire };
  sent: Record<string, unknown>[];
  emit: (msg: Record<string, unknown>) => void;
  exit: (code: number, tail?: string) => void;
} {
  const handlers: ((line: string) => void)[] = [];
  const sent: Record<string, unknown>[] = [];
  let resolveExit!: (v: { code: number | null; tail: string }) => void;
  const exited = new Promise<{ code: number | null; tail: string }>((r) => {
    resolveExit = r;
  });
  const wire: Wire = {
    write(line) {
      for (const l of line.split("\n")) {
        if (l.trim()) sent.push(JSON.parse(l) as Record<string, unknown>);
      }
    },
    onLine(h) {
      handlers.push(h);
    },
  };
  const emit = (msg: Record<string, unknown>) => {
    const text = JSON.stringify(msg);
    for (const h of handlers) h(text);
  };
  return {
    server: { url: "", password: null, pid: 123, exited, kill: () => {}, wire },
    sent,
    emit,
    exit: (code, tail = "") => resolveExit({ code, tail }),
  };
}

describe("StdioAdapter (takt-adapter/1)", () => {
  test("full lifecycle: open, send, part, ask/reply, free, logged, compact, rewind, context_usage, close", async () => {
    const fake = makeFakeServer();
    const launch: Launch = {
      serve_argv: [],
      adapter_argv: ["takt", "cli-adapter"],
      adapter_config: { mode: "code" },
      harness: "adapter",
      cwd: "/repo",
    };
    const adapter = new StdioAdapter(launch, fake.server, { saved: 1 });
    const events: unknown[] = [];
    const asks: unknown[] = [];
    const answers: unknown[] = [];
    const states: unknown[] = [];
    const delivered: unknown[] = [];
    const ended: unknown[] = [];
    const sink: Sink = {
      turn: 1,
      turnStarted: () => events.push("turn_started"),
      part: (e) => events.push(e),
      asked: (a) => asks.push(a),
      answered: (id, r) => answers.push([id, r]),
      turnEnded: (reason, err) => ended.push([reason, err]),
      reconnecting: (err) => events.push(["reconnecting", err]),
      logged: (id) => id === "already-logged",
      state: (patch) => states.push(patch),
      delivered: (text, src) => delivered.push([text, src]),
      free: async () => true,
    };
    adapter.watch(sink);

    // open
    const openPromise = adapter.open(null);
    expect(fake.sent[0].type).toBe("open");
    expect(fake.sent[0].config).toEqual({ mode: "code" });
    fake.emit({
      type: "opened",
      id: fake.sent[0].id,
      thread_id: "thr-1",
      mid_turn: "reported",
      supports_compact: true,
      supports_rewind: true,
      supports_context_usage: true,
      turn_ref: "ref-0",
    });
    expect(await openPromise).toBe("thr-1");
    expect(adapter.midTurn).toBe("reported");
    expect(adapter.turnRef()).toBe("ref-0");
    expect(adapter.compact).toBeDefined();
    expect(adapter.rewind).toBeDefined();
    expect(adapter.contextUsage).toBeDefined();

    // send
    const sendPromise = adapter.send("hello", false, "user");
    const sendReq = fake.sent.at(-1)!;
    expect(sendReq.type).toBe("send");
    fake.emit({ type: "sent", id: sendReq.id, result: "sent" });
    expect(await sendPromise).toBe("sent");

    // notifications
    fake.emit({ type: "turn_started", turn_ref: "ref-1" });
    fake.emit({ type: "part", event: { kind: "text", id: "1:t1", text: "Hi!" } });
    fake.emit({ type: "state", patch: { cost: 0.05 } });
    fake.emit({ type: "delivered", text: "steer msg", source: "user" });
    fake.emit({ type: "asked", ask: { id: "a1", kind: "permission", text: "run?", options: ["once", "reject"] } });
    expect(asks).toHaveLength(1);
    expect(states).toEqual([{ cost: 0.05 }]);
    expect(delivered).toEqual([["steer msg", "user"]]);

    // reply
    const replyPromise = adapter.reply({ id: "a1", kind: "permission", text: "run?", options: ["once", "reject"] }, "once");
    const replyReq = fake.sent.at(-1)!;
    expect(replyReq.type).toBe("reply");
    fake.emit({ type: "ok", id: replyReq.id });
    await replyPromise;

    // adapter -> holder queries: free & logged
    fake.emit({ type: "free", req: "r1" });
    await until(() => fake.sent.some((m) => m.type === "res" && m.req === "r1"));
    expect(fake.sent.at(-1)).toEqual({ type: "res", req: "r1", ok: true });

    fake.emit({ type: "logged", req: "r2", event_id: "already-logged" });
    expect(fake.sent.at(-1)).toEqual({ type: "res", req: "r2", ok: true });
    fake.emit({ type: "logged", req: "r3", event_id: "missing" });
    expect(fake.sent.at(-1)).toEqual({ type: "res", req: "r3", ok: false });

    fake.emit({ type: "turn_ended", reason: "stop" });
    expect(ended).toEqual([["stop", undefined]]);

    // compact
    const compactPromise = adapter.compact!();
    const compactReq = fake.sent.at(-1)!;
    fake.emit({ type: "compacted", id: compactReq.id, after: 12000 });
    expect(await compactPromise).toEqual({ after: 12000 });

    // rewind
    const rewindPromise = adapter.rewind!("thr-1", "ref-0");
    const rewindReq = fake.sent.at(-1)!;
    fake.emit({ type: "rewound", id: rewindReq.id, thread_id: "thr-2", rewound: true });
    expect(await rewindPromise).toEqual({ thread: "thr-2", rewound: true });

    // context_usage
    const ctxPromise = adapter.contextUsage!();
    const ctxReq = fake.sent.at(-1)!;
    fake.emit({ type: "context", id: ctxReq.id, context: { kind: "context", tokens: 5000, window: 200000 } });
    expect(await ctxPromise).toEqual({ kind: "context", tokens: 5000, window: 200000 } as never);

    // close
    const closePromise = adapter.close();
    const closeReq = fake.sent.at(-1)!;
    expect(closeReq.type).toBe("close");
    fake.emit({ type: "exited", id: closeReq.id });
    await closePromise;
  });

  test("rejects pending call when adapter process crashes", async () => {
    const fake = makeFakeServer();
    const adapter = new StdioAdapter(
      { serve_argv: [], adapter_argv: ["takt", "cli-adapter"], harness: "adapter", cwd: "/repo" },
      fake.server,
    );
    const p = adapter.open(null);
    fake.exit(1, "boom");
    await expect(p).rejects.toThrow(/boom/);
  });

  test("once mode works with harness: adapter", async () => {
    const dir = mkdtempSync(join(tmpdir(), "takt-once-adapter-"));
    try {
      const fake = makeFakeServer();
      const launch: Launch = {
        serve_argv: [],
        adapter_argv: ["fake"],
        harness: "adapter",
        cwd: dir,
      };
      const logPath = join(dir, "events.jsonl");
      const promise = runOnce(launch, logPath, "review this", {
        startServer: async () => fake.server,
        adapter: (l, s, st) => new StdioAdapter(l, s, st),
        channelPath: () => "",
        exit: () => {},
      });

      await until(() => fake.sent.some((m) => m.type === "open"));
      const openReq = fake.sent.find((m) => m.type === "open")!;
      fake.emit({ type: "opened", id: openReq.id, thread_id: "t1" });
      await until(() => fake.sent.some((m) => m.type === "send"));
      const sendReq = fake.sent.find((m) => m.type === "send")!;
      fake.emit({ type: "sent", id: sendReq.id, result: "sent" });
      fake.emit({ type: "part", event: { kind: "text", id: "1:t1", text: "LGTM" } });
      fake.emit({ type: "turn_ended", reason: "stop" });
      await until(() => fake.sent.some((m) => m.type === "close"));
      const closeReq = fake.sent.find((m) => m.type === "close");
      if (closeReq) fake.emit({ type: "exited", id: closeReq.id });

      const result = await promise;
      expect(result).toEqual({ text: "LGTM", error: null });
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  test("API 1.8 extensions: open.turn, rewound.{error,state}, compacted.unsupported, tri-state limit, waiting/waits()", async () => {
    const fake = makeFakeServer();
    const launch: Launch = {
      serve_argv: [],
      adapter_argv: ["takt", "cli-adapter"],
      harness: "adapter",
      cwd: "/repo",
    };
    const adapter = new StdioAdapter(launch, fake.server);
    const ended: unknown[] = [];
    const sink: Sink = {
      turn: 4,
      turnStarted: () => {},
      part: () => {},
      asked: () => {},
      answered: () => {},
      turnEnded: (reason, err, at, limit) => ended.push({ reason, err, at, limit }),
      reconnecting: () => {},
      logged: () => false,
      state: () => {},
      delivered: () => {},
      free: async () => false,
    };
    adapter.watch(sink);

    // open sends turn
    const openPromise = adapter.open("thr-1", 4);
    expect(fake.sent[0].turn).toBe(4);
    fake.emit({
      type: "opened",
      id: fake.sent[0].id,
      thread_id: "thr-1",
      supports_compact: true,
      supports_rewind: true,
    });
    expect(await openPromise).toBe("thr-1");

    // waiting / waits()
    expect(adapter.waits()).toBe(false);
    fake.emit({ type: "waiting", value: true });
    expect(adapter.waits()).toBe(true);
    fake.emit({ type: "waiting", value: false });
    expect(adapter.waits()).toBe(false);

    // tri-state limit: null vs undefined vs object
    fake.emit({ type: "turn_ended", reason: "error", error: "bad request", limit: null });
    fake.emit({ type: "turn_ended", reason: "error", error: "rate limit", limit: { resets_at: 1234 } });
    fake.emit({ type: "turn_ended", reason: "error", error: "unknown" });
    expect(ended).toEqual([
      { reason: "error", err: "bad request", at: undefined, limit: null },
      { reason: "error", err: "rate limit", at: undefined, limit: { resets_at: 1234 } },
      { reason: "error", err: "unknown", at: undefined, limit: undefined },
    ]);

    // rewound with error and state
    const rewindPromise = adapter.rewind!("thr-1", "ref-1");
    const rewindReq = fake.sent.at(-1)!;
    fake.emit({
      type: "rewound",
      id: rewindReq.id,
      thread_id: "thr-1",
      rewound: false,
      error: "cannot rewind",
      state: { cursor: 7 },
    });
    expect(await rewindPromise).toEqual({
      thread: "thr-1",
      rewound: false,
      error: "cannot rewind",
      state: { cursor: 7 },
    });

    // compacted with unsupported: true
    const compactPromise = adapter.compact!();
    const compactReq = fake.sent.at(-1)!;
    fake.emit({ type: "compacted", id: compactReq.id, unsupported: true });
    expect(await compactPromise).toEqual({ unsupported: true });
  });

  test("Holder.start() accepts harness: adapter with adapter_argv only (no serve_argv)", async () => {
    const dir = mkdtempSync(join(tmpdir(), "takt-holder-adapter-"));
    try {
      const store = new RecordStore(dir, "s-adapter");
      mkdirSync(store.dir, { recursive: true });
      writeFileSync(
        store.path,
        JSON.stringify({
          sid: "s-adapter",
          status: "running",
          launch: {
            harness: "adapter",
            adapter_argv: ["fake-adapter"],
            cwd: dir,
            version: "1.0.0",
          },
          pending: [],
          queued: [],
        }),
      );
      const fake = makeFakeServer();
      let exitCode: number | null = null;
      const holder = new Holder(store, {
        startServer: async () => fake.server,
        adapter: (l, s, st) => new StdioAdapter(l, s, st),
        channelPath: (s) =>
          process.platform === "win32"
            ? `\\\\.\\pipe\\takt-holder-stdio-${process.pid}-${Math.random().toString(16).slice(2)}-${s}`
            : join(dir, "sock"),
        exit: (c) => {
          exitCode = c;
        },
      });
      const startPromise = holder.start();
      await until(() => fake.sent.some((m) => m.type === "open"));
      const openReq = fake.sent.find((m) => m.type === "open")!;
      expect(openReq).toBeDefined();
      fake.emit({ type: "opened", id: openReq.id, thread_id: "t-ok", supports_compact: true });
      await startPromise;
      expect(store.read()?.thread_id).toBe("t-ok");
      expect(store.read()?.status).toBe("idle");
      expect(exitCode).toBeNull();

      const closePromise = holder.end("done");
      await until(() => fake.sent.some((m) => m.type === "close"));
      const closeReq = fake.sent.find((m) => m.type === "close");
      if (closeReq) fake.emit({ type: "exited", id: closeReq.id });
      await closePromise;
      expect(exitCode).toBe(0);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });
});

describe("declarativeAcp (launch.acp)", () => {
  test("applies auth_method, steers, resumes, advice, and prompt_file_threshold", () => {
    const dir = mkdtempSync(join(tmpdir(), "takt-decl-acp-"));
    try {
      const dialect = declarativeAcp({
        name: "MyACP",
        login_hint: "run myacp login",
        auth_method: "openai",
        steers: true,
        resumes: true,
        mode_fallbacks: { auto: ["default"] },
        effort_aliases: { xhigh: ["extra"] },
        split_effort_suffix: true,
        prompt_file_threshold: 20,
        advice: [{ pattern: "not trusted", message: "trust the folder" }],
      });

      expect(dialect.name).toBe("MyACP");
      expect(dialect.steers).toBe(true);
      expect(dialect.resumes).toBe(true);
      expect(dialect.authMethod([{ id: "openai", name: "OpenAI" }])).toBe("openai");
      expect(dialect.advice?.("workspace is not trusted")).toBe("trust the folder");
      expect(dialect.advice?.("other error")).toBeNull();

      const launch: Launch = { serve_argv: ["myacp"], cwd: dir, prompt_dir: dir, mode: "auto", model: "m1", effort: "xhigh" };
      expect(dialect.settings?.(launch)).toEqual({
        mode: "auto",
        modeFallbacks: { auto: ["default"] },
        model: "m1",
        effort: "xhigh",
        names: { xhigh: ["extra"] },
        splitEffortSuffix: true,
      });

      expect(dialect.prompt?.("short", launch)).toBe("short");
      const longText = "x".repeat(50);
      const offloaded = dialect.prompt?.(longText, launch) ?? "";
      expect(offloaded).toContain("Read the full instructions from ");
      const match = /from (.+) and follow/.exec(offloaded);
      expect(match).not.toBeNull();
      expect(readFileSync(match![1], "utf8")).toBe(longText);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });
});
