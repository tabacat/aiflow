import {
  type Adapter,
  type Ask,
  NoAnswer,
  type Rewound,
  type Server,
  type Sink,
  type Source,
  type UsageLimit,
} from "./adapter";
import type { ContextEvent, Event } from "./events";
import type { Launch } from "./record";
import type { Wire } from "./stdio";

type Obj = Record<string, unknown>;

interface PendingCall {
  resolve: (msg: Obj) => void;
  reject: (err: Error) => void;
  method: string;
}

const DefaultTimeouts = {
  open: 180_000,
  call: 60_000,
  compact: 600_000,
  close: 5_000,
};

/**
 * Adapter client speaking `aiflow-adapter/1` over JSON lines on stdio (`launch.harness === "adapter"`).
 * Works with both pure-C# adapters (`aiflow cli-adapter`) and bundled JS/script adapters.
 */
export class StdioAdapter implements Adapter {
  private readonly wire: Wire;
  private nextId = 1;
  private readonly calls = new Map<string, PendingCall>();
  private sink: Sink | null = null;
  private readonly early: ((sink: Sink) => void)[] = [];
  private closedWith: Error | null = null;
  private _midTurn: "reported" | "never" | undefined = undefined;
  private _turnRef: string | null = null;
  private _waiting = false;

  compact?: () => Promise<{ after?: number; unsupported?: boolean }>;
  rewind?: (threadId: string, ref: string) => Promise<Rewound>;
  contextUsage?: () => Promise<ContextEvent | null>;

  constructor(
    readonly launch: Launch,
    server: Server,
    private readonly state: Record<string, unknown> = {},
    private readonly timeouts = DefaultTimeouts,
  ) {
    if (!server.wire) {
      throw new Error("the stdio adapter needs a stdio process");
    }
    this.wire = server.wire;
    this.wire.onLine((line) => this.onLine(line));
    void server.exited.then(({ code, tail }) => {
      const err = new Error(`adapter exited (code ${code})${tail ? `: ${tail.slice(-500)}` : ""}`);
      this.failPending(err);
    });
  }

  get midTurn(): "reported" | "never" | undefined {
    return this._midTurn;
  }

  turnRef(): string | null {
    return this._turnRef;
  }

  waits(): boolean {
    return this._waiting;
  }

  watch(sink: Sink): void {
    this.sink = sink;
    for (const fn of this.early.splice(0)) {
      fn(sink);
    }
  }

  async open(threadId: string | null, turn?: number): Promise<string> {
    const res = await this.call(
      "open",
      {
        thread_id: threadId,
        cwd: this.launch.cwd,
        config: this.launch.adapter_config ?? null,
        adapter_state: this.state,
        env: this.launch.env ?? null,
        launch: this.launch,
        turn: turn ?? this.sink?.turn ?? 0,
      },
      this.timeouts.open,
    );
    if (res.mid_turn === "reported" || res.mid_turn === "never") {
      this._midTurn = res.mid_turn;
    } else {
      this._midTurn = undefined;
    }
    if (typeof res.turn_ref === "string") {
      this._turnRef = res.turn_ref;
    }
    if (res.supports_compact === true) {
      this.compact = async () => {
        const c = await this.call("compact", {}, this.timeouts.compact);
        return {
          ...(typeof c.after === "number" ? { after: c.after } : {}),
          ...(c.unsupported === true ? { unsupported: true } : {}),
        };
      };
    }
    if (res.supports_rewind === true) {
      this.rewind = async (tid: string, ref: string) => {
        const r = await this.call("rewind", { thread_id: tid, ref }, this.timeouts.call);
        return {
          thread: typeof r.thread_id === "string" ? r.thread_id : tid,
          rewound: r.rewound === true,
          ...(typeof r.error === "string" ? { error: r.error } : {}),
          ...(r.state && typeof r.state === "object" ? { state: r.state as Record<string, unknown> } : {}),
        };
      };
    }
    if (res.supports_context_usage === true) {
      this.contextUsage = async () => {
        const c = await this.call("context_usage", {}, this.timeouts.call);
        return (c.context && typeof c.context === "object" ? (c.context as ContextEvent) : null);
      };
    }
    const openedThread = typeof res.thread_id === "string" ? res.thread_id : "";
    if (!openedThread) {
      throw new Error("adapter opened without thread_id");
    }
    return openedThread;
  }

  async send(text: string, busy: boolean, source: Source): Promise<"sent" | "queued"> {
    const res = await this.call("send", { text, busy, source }, this.timeouts.call);
    return res.result === "queued" ? "queued" : "sent";
  }

  async interrupt(): Promise<void> {
    await this.call("interrupt", {}, this.timeouts.call);
  }

  async reply(ask: Ask, reply: string | string[], text?: string): Promise<void> {
    await this.call(
      "reply",
      {
        ask_id: ask.id,
        ask_kind: ask.kind,
        reply,
        ...(text !== undefined ? { text } : {}),
        ask,
      },
      this.timeouts.call,
    );
  }

  async close(): Promise<void> {
    if (this.closedWith) {
      return;
    }
    try {
      await this.call("close", {}, this.timeouts.close);
    } catch {
      // adapter may already have exited
    }
    this.failPending(new Error("adapter closed"));
  }

  private call(type: string, body: Obj, ms: number): Promise<Obj> {
    if (this.closedWith) {
      return Promise.reject(this.closedWith);
    }
    const id = `c${this.nextId++}`;
    return new Promise<Obj>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.calls.delete(id);
        reject(new NoAnswer(type, ms));
      }, ms);
      this.calls.set(id, {
        method: type,
        resolve: (msg) => {
          clearTimeout(timer);
          resolve(msg);
        },
        reject: (err) => {
          clearTimeout(timer);
          reject(err);
        },
      });
      this.write({ type, id, ...body });
    });
  }

  private write(msg: Obj): void {
    if (this.closedWith) {
      return;
    }
    try {
      this.wire.write(`${JSON.stringify(msg)}\n`);
    } catch (e) {
      this.failPending(e instanceof Error ? e : new Error(String(e)));
    }
  }

  private failPending(err: Error): void {
    if (this.closedWith) {
      return;
    }
    this.closedWith = err;
    for (const pending of this.calls.values()) {
      pending.reject(err);
    }
    this.calls.clear();
  }

  private report(fn: (sink: Sink) => void): void {
    if (this.sink) {
      fn(this.sink);
    } else {
      this.early.push(fn);
    }
  }

  private onLine(line: string): void {
    if (!line.trim()) {
      return;
    }
    let msg: Obj;
    try {
      msg = JSON.parse(line) as Obj;
    } catch {
      process.stderr.write(`aiflow-adapter/1: not JSON: ${line.slice(0, 200)}\n`);
      return;
    }

    const id = typeof msg.id === "string" ? msg.id : null;
    if (id && this.calls.has(id)) {
      const pending = this.calls.get(id)!;
      this.calls.delete(id);
      if (msg.type === "error") {
        pending.reject(new Error(typeof msg.error === "string" ? msg.error : `${pending.method} failed`));
      } else {
        pending.resolve(msg);
      }
      return;
    }

    const type = typeof msg.type === "string" ? msg.type : "";
    switch (type) {
      case "turn_started":
        if (typeof msg.turn_ref === "string") {
          this._turnRef = msg.turn_ref;
        }
        this.report((s) => s.turnStarted());
        break;
      case "part":
        if (msg.event && typeof msg.event === "object") {
          this.report((s) => s.part(msg.event as Event));
        }
        break;
      case "asked":
        if (msg.ask && typeof msg.ask === "object") {
          this.report((s) => s.asked(msg.ask as Ask));
        }
        break;
      case "answered":
        if (typeof msg.ask_id === "string") {
          this.report((s) => s.answered(msg.ask_id as string, typeof msg.reply === "string" ? msg.reply : ""));
        }
        break;
      case "turn_ended": {
        if (typeof msg.turn_ref === "string") {
          this._turnRef = msg.turn_ref;
        }
        const reason = msg.reason === "interrupted" || msg.reason === "error" ? msg.reason : "stop";
        const error = typeof msg.error === "string" ? msg.error : undefined;
        const at = typeof msg.at === "number" ? msg.at : undefined;
        const limit: UsageLimit | null | undefined =
          "limit" in msg && msg.limit === null
            ? null
            : msg.limit && typeof msg.limit === "object"
              ? (msg.limit as UsageLimit)
              : undefined;
        this.report((s) => s.turnEnded(reason, error, at, limit));
        break;
      }
      case "waiting":
        this._waiting = msg.value === true;
        break;
      case "state":
        if (msg.patch && typeof msg.patch === "object") {
          this.report((s) => s.state(msg.patch as Record<string, unknown>));
        }
        break;
      case "delivered":
        if (typeof msg.text === "string") {
          const source = (typeof msg.source === "string" ? msg.source : "user") as Source;
          this.report((s) => s.delivered(msg.text as string, source));
        }
        break;
      case "reconnecting":
        this.report((s) => s.reconnecting(typeof msg.error === "string" ? msg.error : "reconnecting"));
        break;
      case "free": {
        const req = typeof msg.req === "string" ? msg.req : "";
        if (!req) break;
        const respond = (ok: boolean) => this.write({ type: "res", req, ok });
        if (this.sink) {
          void this.sink.free().then(respond, () => respond(false));
        } else {
          respond(false);
        }
        break;
      }
      case "logged": {
        const req = typeof msg.req === "string" ? msg.req : "";
        const eventId = typeof msg.event_id === "string" ? msg.event_id : "";
        if (!req) break;
        const ok = this.sink ? this.sink.logged(eventId) : false;
        this.write({ type: "res", req, ok });
        break;
      }
      case "exited": {
        const err = typeof msg.error === "string" ? new Error(msg.error) : new Error("adapter exited");
        this.failPending(err);
        break;
      }
    }
  }
}
