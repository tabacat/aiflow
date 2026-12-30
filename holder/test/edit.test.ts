import { afterEach, describe, expect, test } from "bun:test";
import type { Adapter, Rewound, Sink } from "../src/adapter";
import { CorrectionNote, Holder } from "../src/holder";
import type { PendingMessage, SessionRecord } from "../src/record";
import { type AdapterRig, kinds, rig, until } from "./helpers";

/** An agent that can forget a message; a test takes the members away or lets them fail. */
class FakeAdapter implements Adapter {
  sink: Sink | null = null;
  readonly sent: string[] = [];
  readonly opened: (string | null)[] = [];
  readonly rewinds: string[][] = [];
  closed = false;
  refuses = false;
  turnRef?: () => string | null = () => `ref-${this.sent.length}`;
  rewind?: (thread: string, ref: string) => Promise<Rewound> = async (thread, ref) => {
    this.rewinds.push([thread, ref]);
    return { thread, rewound: true };
  };

  async open(thread: string | null): Promise<string> {
    this.opened.push(thread);
    return thread ?? "thr";
  }
  watch(sink: Sink): void {
    this.sink = sink;
  }
  async send(text: string): Promise<"sent"> {
    if (this.refuses) {
      throw new Error("no more messages");
    }
    this.sent.push(text);
    return "sent";
  }
  async interrupt(): Promise<void> {
    this.sink?.turnEnded("interrupted");
  }
  async reply(): Promise<void> {}
  async close(): Promise<void> {
    this.closed = true;
  }
}

const rigs: AdapterRig[] = [];
afterEach(async () => {
  for (const r of rigs.splice(0)) {
    await r.holder.end("test end");
    r.cleanup();
  }
});

/** A holder over fake adapters: each start of the agent takes the next one, the last one stays. */
function over(adapters: FakeAdapter[], record: Partial<SessionRecord> = {}): AdapterRig {
  const r = rig({}, record);
  let starts = 0;
  r.holder.deps.adapter = () => adapters[Math.min(starts++, adapters.length - 1)];
  rigs.push(r);
  return r;
}

/** The next holder of the session. */
async function again(r: AdapterRig, ...adapters: FakeAdapter[]): Promise<void> {
  await r.holder.end("the next one");
  let starts = 0;
  r.holder = new Holder(r.store, { ...r.holder.deps, adapter: () => adapters[Math.min(starts++, adapters.length - 1)] });
  await r.holder.start();
}

const edited = (more: Partial<PendingMessage> = {}): Partial<SessionRecord> => ({
  thread_id: "thr",
  edit: { turn: 4, ref: "ref-old" },
  pending: [{ id: "m1", text: "new words", source: "panel", note: "for the agent", edits: { turn: 4, ref: "ref-old" }, ...more }],
});
const starts = (r: { lines(): Record<string, unknown>[] }) => r.lines().filter((l) => l.kind === "turn_start");
const users = (r: { lines(): Record<string, unknown>[] }) => r.lines().filter((l) => l.kind === "user").map((l) => l.text);

describe("the stopped turn that the user can change", () => {
  test("it has their message only; it outlives the holder and ends with the next turn", async () => {
    const agent = new FakeAdapter();
    const r = over([agent]);
    await r.holder.start();
    await r.holder.send("do it", "panel");
    await r.holder.interrupt();
    await until(() => r.record().status === "idle");
    expect(r.record().edit).toEqual({ turn: 1, ref: "ref-1" });

    await again(r, agent); // without a message: no turn starts
    expect(r.record().edit).toEqual({ turn: 1, ref: "ref-1" });

    await r.holder.send("something else", "panel");
    await until(() => r.record().status === "running");
    expect(r.record().edit).toBeNull();
  });

  test("the end of the holder in a turn stops the turn too", async () => {
    const r = over([new FakeAdapter()]);
    await r.holder.start();
    await r.holder.send("do it", "panel");
    await r.holder.end("closed");
    expect(r.record().edit).toEqual({ turn: 1, ref: "ref-1" });
  });

  test("with a message of the queue it can only be corrected; without one of the user there is nothing to change", async () => {
    const r = over([new FakeAdapter()]);
    await r.holder.start();
    await r.holder.send("mine", "panel");
    await r.holder.send("of the queue", "queue");
    await r.holder.interrupt();
    await until(() => r.record().status === "idle");
    expect(r.record().edit).toEqual({ turn: 1, ref: null });

    await r.holder.send("of the queue", "queue");
    await r.holder.interrupt();
    await until(() => r.record().status === "idle");
    expect(r.record().edit).toBeNull();
  });

  test("a message of the queue that the log shows under the one of the user counts too", async () => {
    const message = (id: string, source: string) => ({ id, text: id, source });
    const r = over([new FakeAdapter()], { pending: [message("mine", "panel"), message("instructions", "queue")] });
    await r.holder.start();
    await r.holder.interrupt();
    await until(() => r.record().status === "idle");
    expect(r.record().edit).toEqual({ turn: 1, ref: null });
  });

  test("a turn that the agent began itself is only corrected", async () => {
    const agent = new FakeAdapter();
    const r = over([agent]);
    await r.holder.start();
    agent.sink?.turnStarted();
    await r.holder.send("and this", "panel");
    expect(await r.holder.free()).toBe(true);
    await r.holder.interrupt();
    await until(() => r.record().status === "idle");
    expect(r.record().edit).toEqual({ turn: 1, ref: null });
  });

  test("a message that waits comes after it: the next turn starts and there is nothing to change", async () => {
    const r = over([new FakeAdapter()]);
    await r.holder.start();
    await r.holder.send("first", "panel");
    await r.holder.send("second", "panel");
    await r.holder.interrupt();
    await until(() => starts(r).length === 2);
    await until(() => r.record().status === "running");
    expect(r.record().edit).toBeNull();
  });

  test.each(["stop", "error"] as const)("a turn that ended with %s is not one", async (reason) => {
    const agent = new FakeAdapter();
    const r = over([agent]);
    await r.holder.start();
    await r.holder.send("do it", "panel");
    agent.sink?.turnEnded(reason, reason === "error" ? "no luck" : undefined);
    await until(() => ["idle", "failed"].includes(String(r.record().status)));
    expect(r.record().edit).toBeNull();
  });

  test("an agent that cannot forget gives no ref", async () => {
    const agent = new FakeAdapter();
    agent.rewind = undefined;
    const r = over([agent]);
    await r.holder.start();
    await r.holder.send("do it", "panel");
    await r.holder.interrupt();
    await until(() => r.record().status === "idle");
    expect(r.record().edit).toEqual({ turn: 1, ref: null });
  });
});

describe("a start with a changed message", () => {
  test("opens the session before the old one; the note goes to the agent and not to the log", async () => {
    const agent = new FakeAdapter();
    agent.rewind = async () => ({ thread: "thr-2", rewound: true, state: { copied: "x" } });
    const r = over([agent], { ...edited(), adapter_state: { kept: 1 } });
    await r.holder.start();

    expect(agent.opened).toEqual([]);
    expect(agent.sent).toEqual(["new words\n\nfor the agent"]);
    expect(users(r)).toEqual(["new words"]);
    expect(starts(r)[0]).toMatchObject({ replaces: 4, rewound: true });
    expect(r.record()).toMatchObject({ thread_id: "thr-2", adapter_state: { kept: 1, copied: "x" }, pending: [], edit: null });
  });

  test("each message keeps its own note", async () => {
    const agent = new FakeAdapter();
    const record = edited();
    record.pending?.push({ id: "m2", text: "and this", source: "panel" });
    const r = over([agent], record);
    await r.holder.start();
    expect(agent.sent).toEqual(["new words\n\nfor the agent\n\nand this"]);
    expect(users(r)).toEqual(["new words\n\nand this"]);
  });

  test("a rewind that fails becomes a correction in a new process of the agent", async () => {
    const [first, second] = [new FakeAdapter(), new FakeAdapter()];
    first.rewind = async () => {
      throw new Error("no such message");
    };
    const r = over([first, second], edited());
    await r.holder.start();

    expect(first.closed).toBe(true);
    expect(r.killed.value).toBe(true);
    expect(second.opened).toEqual(["thr"]);
    expect(second.sent).toEqual([`new words\n\n${CorrectionNote}`]);
    expect(users(r)).toEqual(["new words"]);
    expect(starts(r)[0]).toMatchObject({ replaces: 4, rewound: false });
    const told = r.lines().find((l) => l.code === "rewind_failed");
    expect(String(told?.text)).toContain("no such message");
    expect(kinds(r.lines()).slice(0, 2)).toEqual(["system", "turn_start"]);
  });

  test("an agent that opened the session without the rewind goes on in the same process", async () => {
    const agent = new FakeAdapter();
    agent.rewind = async (thread) => ({ thread, rewound: false, error: "too old" });
    const r = over([agent], edited());
    await r.holder.start();
    expect(r.killed.value).toBe(false);
    expect(agent.sent).toEqual([`new words\n\n${CorrectionNote}`]);
    expect(starts(r)[0]).toMatchObject({ rewound: false });
  });

  test("an agent of another version that cannot forget gets a correction", async () => {
    const agent = new FakeAdapter();
    agent.rewind = undefined;
    const r = over([agent], edited());
    await r.holder.start();
    expect(agent.opened).toEqual(["thr"]);
    expect(agent.sent).toEqual([`new words\n\n${CorrectionNote}`]);
  });

  test("a start after a failed rewind does not try it again", async () => {
    const [first, second, third] = [new FakeAdapter(), new FakeAdapter(), new FakeAdapter()];
    first.rewind = async () => {
      throw new Error("no such message");
    };
    second.open = async () => {
      throw new Error("the process did not come up");
    };
    const r = over([first, second], edited());
    await r.holder.start();
    expect(r.record().status).toBe("failed");
    expect(r.record().edit).toEqual({ turn: 4, ref: null });
    expect(r.record().pending).toEqual([{ id: "m1", text: "new words", source: "panel", edits: { turn: 4, ref: null } }]);

    await again(r, third);
    expect(third.rewinds).toEqual([]);
    expect(third.sent).toEqual([`new words\n\n${CorrectionNote}`]);
  });

  test("a start after a rewind whose message did not arrive does it again", async () => {
    const [first, second] = [new FakeAdapter(), new FakeAdapter()];
    first.refuses = true;
    const r = over([first], edited());
    await r.holder.start();
    expect(r.record().status).toBe("failed");

    await again(r, second);
    expect(second.rewinds).toEqual([["thr", "ref-old"]]);
    expect(second.sent).toEqual(["new words\n\nfor the agent"]);
    expect(starts(r).map((l) => [l.replaces, l.rewound])).toEqual([[4, true], [4, true]]);
  });
});

describe("a correction over the channel", () => {
  async function stopped(): Promise<{ r: Rig; agent: FakeAdapter }> {
    const agent = new FakeAdapter();
    agent.rewind = undefined;
    const r = over([agent]);
    await r.holder.start();
    await r.holder.send("old words", "panel");
    await r.holder.interrupt();
    return { r, agent };
  }
  const correct = (r: Rig, turn: number) => r.holder.command({ cmd: "send", text: "new words", source: "panel", edits: { turn } });

  test("an idle holder starts a turn in the place of the stopped one", async () => {
    const { r, agent } = await stopped();
    expect(await correct(r, 1)).toEqual({ ok: true });
    expect(agent.sent.at(-1)).toBe(`new words\n\n${CorrectionNote}`);
    expect(users(r)).toEqual(["old words", "new words"]);
    expect(starts(r)[1]).toMatchObject({ turn: 2, replaces: 1, rewound: false });
  });

  test("a turn that runs and an old number are refused, and nothing is sent", async () => {
    const { r, agent } = await stopped();
    expect(await correct(r, 7)).toMatchObject({ ok: false, busy: true });
    await r.holder.send("something else", "panel");
    expect(await correct(r, 1)).toMatchObject({ ok: false, busy: true });
    expect(agent.sent).toEqual(["old words", "something else"]);
  });
});
