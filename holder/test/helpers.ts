import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import type { Adapter, Ask, Rewound, Server, Sink, Source, UsageLimit } from "../src/adapter";
import { channelPath } from "../src/channel";
import { type ContextEvent, type Event } from "../src/events";
import { Holder, type HolderDeps } from "../src/holder";
import { type Launch, RecordStore, type SessionRecord } from "../src/record";

/** Waits until `pred()` returns true, or throws after `ms`. */
export async function until(pred: () => boolean, ms = 5000): Promise<void> {
  const end = Date.now() + ms;
  while (!pred()) {
    if (Date.now() > end) {
      throw new Error(`timed out after ${ms} ms`);
    }
    await new Promise((r) => setTimeout(r, 10));
  }
}

export const kinds = (lines: Event[]): string[] => lines.map((l) => l.kind);

/** Controllable in-memory `Adapter` for holder unit tests. */
export class FakeAdapter implements Adapter {
  sink: Sink | null = null;
  threadId = "thr_1";
  sent: { text: string; busy: boolean; source: Source }[] = [];
  replies: { ask: Ask; reply: string | string[]; text?: string }[] = [];
  interrupts = 0;
  compacts = 0;
  rewinds: { thread: string; ref: string }[] = [];
  closed = false;
  midTurn?: "reported" | "never" = undefined;
  waitsHandler: () => boolean = () => false;
  openHandler?: (threadId: string | null, turn?: number) => Promise<string>;
  sendHandler?: (text: string, busy: boolean, source: Source) => Promise<"sent" | "queued" | void>;
  interruptHandler?: () => Promise<void>;
  replyHandler?: (ask: Ask, reply: string | string[], text?: string) => Promise<void>;
  compactHandler?: () => Promise<{ after?: number; unsupported?: boolean } | void>;
  rewindHandler?: (threadId: string, ref: string) => Promise<Rewound>;
  turnRefHandler?: () => string | null;
  contextUsageHandler?: () => Promise<ContextEvent | null>;

  private readonly pendingAsks = new Map<string, (res: { reply: string | string[]; text?: string }) => void>();

  async open(threadId: string | null, turn?: number): Promise<string> {
    if (this.openHandler) {
      return this.openHandler(threadId, turn);
    }
    return threadId ?? this.threadId;
  }

  watch(sink: Sink): void {
    this.sink = sink;
  }

  async send(text: string, busy: boolean, source: Source): Promise<"sent" | "queued"> {
    this.sent.push({ text, busy, source });
    if (this.sendHandler) {
      const res = await this.sendHandler(text, busy, source);
      return res === "queued" ? "queued" : "sent";
    }
    return "sent";
  }

  async interrupt(): Promise<void> {
    this.interrupts++;
    if (this.interruptHandler) {
      return this.interruptHandler();
    }
  }

  async reply(ask: Ask, reply: string | string[], text?: string): Promise<void> {
    this.replies.push({ ask, reply, text });
    const waiter = this.pendingAsks.get(ask.id);
    if (waiter) {
      this.pendingAsks.delete(ask.id);
      waiter({ reply, text });
    }
    if (this.replyHandler) {
      return this.replyHandler(ask, reply, text);
    }
  }

  async compact(): Promise<{ after?: number; unsupported?: boolean }> {
    this.compacts++;
    if (this.compactHandler) {
      return (await this.compactHandler()) ?? {};
    }
    return {};
  }

  async rewind(threadId: string, ref: string): Promise<Rewound> {
    this.rewinds.push({ thread: threadId, ref });
    if (this.rewindHandler) {
      return this.rewindHandler(threadId, ref);
    }
    return { thread: threadId, rewound: true };
  }

  turnRef(): string | null {
    return this.turnRefHandler ? this.turnRefHandler() : null;
  }

  waits(): boolean {
    return this.waitsHandler();
  }

  async contextUsage(): Promise<ContextEvent | null> {
    return this.contextUsageHandler ? this.contextUsageHandler() : null;
  }

  async close(): Promise<void> {
    this.closed = true;
  }

  /** Raises an ask on `sink` and returns a promise that resolves when `reply()` is called for it. */
  ask(ask: Ask): Promise<{ reply: string | string[]; text?: string }> {
    return new Promise((resolve) => {
      this.pendingAsks.set(ask.id, resolve);
      this.sink?.asked(ask);
    });
  }

  /** Ends the current turn on `sink`. */
  endTurn(reason: "stop" | "interrupted" | "error" = "stop", error?: string, limit?: UsageLimit | null): void {
    this.sink?.turnEnded(reason, error, undefined, limit);
  }
}

export interface FakeServerHandle {
  server: Server;
  killed: { value: boolean };
  exit(code: number | null, tail?: string): void;
}

export function makeFakeServer(pid = 4242): FakeServerHandle {
  let resolveExit!: (v: { code: number | null; tail: string }) => void;
  let exitedDone = false;
  const exited = new Promise<{ code: number | null; tail: string }>((r) => {
    resolveExit = r;
  });
  const killed = { value: false };
  const exit = (code: number | null, tail = "") => {
    if (!exitedDone) {
      exitedDone = true;
      resolveExit({ code, tail });
    }
  };
  const server: Server = {
    url: "",
    password: null,
    pid,
    exited,
    kill() {
      killed.value = true;
      exit(0, "");
    },
  };
  return { server, killed, exit };
}

export interface AdapterRig {
  home: string;
  sid: string;
  store: RecordStore;
  holder: Holder;
  adapter: FakeAdapter;
  exits: number[];
  killed: { value: boolean };
  serverExit(code: number | null, tail?: string): void;
  record(): SessionRecord;
  lines(): Event[];
  of(kind: string): Event[];
  stop(): Promise<void>;
  cleanup(): void;
}

export function rig(
  launchExtra: Partial<Launch> = {},
  recordExtra: Partial<SessionRecord> = {},
  opts: {
    startServer?: (launch: Launch) => Promise<Server>;
    adapterFactory?: (launch: Launch, server: Server, state: Record<string, unknown>) => Adapter;
    claim?: string;
  } = {},
): AdapterRig {
  const home = mkdtempSync(join(tmpdir(), "aiflow-holder-test-"));
  const sid = recordExtra.sid ?? `adapter-${Math.random().toString(36).slice(2, 10)}`;
  const store = new RecordStore(home, sid);
  const launch: Launch = {
    harness: "adapter",
    serve_argv: ["fake-adapter"],
    cwd: home,
    version: "1.0.0",
    ...launchExtra,
  };
  const initial: SessionRecord = {
    sid,
    tool: "adapter",
    thread_id: null,
    cwd: home,
    status: "idle",
    launch,
    ...recordExtra,
  };
  mkdirSync(dirname(store.path), { recursive: true });
  writeFileSync(store.path, JSON.stringify(initial));

  let srv = makeFakeServer();
  const killed = { value: false };
  const bindServer = (next: FakeServerHandle): Server => {
    srv = next;
    return {
      ...next.server,
      kill() {
        killed.value = true;
        next.server.kill();
      },
    };
  };
  let startedOnce = false;
  const adapter = new FakeAdapter();
  const exits: number[] = [];
  const deps: HolderDeps = {
    startServer:
      opts.startServer ??
      (async () => {
        if (startedOnce) {
          return bindServer(makeFakeServer());
        }
        startedOnce = true;
        return bindServer(srv);
      }),
    adapter: opts.adapterFactory ?? (() => adapter),
    channelPath: (id) => channelPath(`${id}-${Math.random().toString(36).slice(2, 8)}`),
    exit: (code) => exits.push(code),
  };
  const holder = new Holder(store, deps, opts.claim);
  const logPath = store.path.replace(/\.json$/, ".jsonl");

  const record = () => store.read()!;
  const lines = (): Event[] =>
    existsSync(logPath)
      ? readFileSync(logPath, "utf8")
          .split("\n")
          .filter((l) => l.trim().length > 0)
          .map((l) => JSON.parse(l) as Event)
      : [];
  const of = (kind: string) => lines().filter((e) => e.kind === kind);
  const stop = async () => {
    try {
      await holder.end("test");
    } catch {
      // ignore if already ended
    }
  };
  const cleanup = () => {
    try {
      rmSync(home, { recursive: true, force: true });
    } catch {
      // best effort
    }
  };

  return {
    home,
    sid,
    store,
    holder,
    adapter,
    exits,
    killed,
    serverExit: (code, tail) => srv.exit(code, tail),
    record,
    lines,
    of,
    stop,
    cleanup,
  };
}

/** Starts `r.holder` and waits until the holder has recorded its channel in the session record. */
export async function started(r: AdapterRig): Promise<void> {
  await r.holder.start();
  await until(() => r.record()?.holder != null);
}
