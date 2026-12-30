import { afterEach, describe, expect, test } from "bun:test";
import type { UsageLimit } from "../src/adapter";
import { LimitNote } from "../src/holder";
import type { PendingMessage, SessionRecord } from "../src/record";
import { acpRig } from "./fake-acp";
import { type AdapterRig, rig, started, until } from "./helpers";

const Words = "You've hit your usage limit. Resets at 5pm.";
const rigs: AdapterRig[] = [];
afterEach(async () => {
  for (const r of rigs.splice(0)) {
    await r.stop();
    r.cleanup();
  }
});

const prompts = (r: AdapterRig) => r.adapter.sent.map((s) => s.text);
const fails = (r: AdapterRig, message = Words, limit?: UsageLimit | null) => r.adapter.endTurn("error", message, limit);
const message = (text: string, rest: Partial<PendingMessage> = {}): PendingMessage => ({ id: text, text, source: "panel", ...rest });
const waiting = (r: { record(): SessionRecord }) => (r.record().pending ?? []).map(({ text, source, note }) => ({ text, source, ...(note ? { note } : {}) }));

async function opened(record: Partial<SessionRecord> = {}): Promise<AdapterRig> {
  const r = rig({}, record);
  rigs.push(r);
  await started(r);
  return r;
}

const ended = (r: { exits: number[] }) => until(() => r.exits.length > 0);

/** The agent runs a tool in the turn. */
async function works(r: AdapterRig): Promise<void> {
  r.adapter.sink?.part({ kind: "tool", id: "t", name: "shell", title: "ls", input: { command: "ls" }, status: "running" });
  await until(() => r.lines().some((l) => l.kind === "tool"));
}

describe("a turn that ends at the usage limit", () => {
  test("gives the message back as it was when the agent did nothing", async () => {
    const r = await opened();
    await r.holder.send("fix it", "panel");
    fails(r);
    await ended(r);
    expect(waiting(r)).toEqual([{ text: "fix it", source: "panel" }]);
    const record = r.record();
    expect(record).toMatchObject({ status: "failed", error: Words, holder: null, queued: [], limit_wait: { text: Words, tries: 1 } });
    expect(Date.now() - Date.parse(record.limit_wait!.at)).toBeLessThan(60_000);
    expect(r.lines().find((l) => l.kind === "turn_end")).toMatchObject({ reason: "error", error: Words });
  });

  test("gives it back with a note when a part of the work is done, and with what the user wrote meanwhile", async () => {
    const r = await opened();
    await r.holder.send("fix it", "panel");
    await works(r);
    await r.holder.send("and this", "panel");
    await until(() => r.record().queued?.length === 1);
    fails(r);
    await ended(r);
    expect(waiting(r)).toEqual([
      { text: "fix it", source: "panel", note: LimitNote },
      { text: "and this", source: "panel" },
    ]);
  });

  test("keeps the messages of a start in progress in order, once each, and the note of the first attempt", async () => {
    const r = rig(
      {},
      {
        pending: [message("one", { note: LimitNote }), message("two", { note: LimitNote, edits: { turn: 3, ref: null } }), message("go on", { source: "queue" })],
        limit_wait: { at: "2026-12-01T10:00:00Z", tries: 2 },
      },
    );
    rigs.push(r);
    r.adapter.sendHandler = async () => {
      await r.store.update((x) => {
        x.pending = [...(x.pending ?? []), message("late")];
      });
      throw new Error(`HTTP 429 ${Words}`);
    };
    await r.holder.start();
    await ended(r);
    expect(prompts(r)[0].split(LimitNote).length).toBe(2);
    expect(waiting(r)).toEqual([
      { text: "one", source: "panel", note: LimitNote },
      { text: "two", source: "panel", note: LimitNote },
      { text: "late", source: "panel" },
    ]);
    expect(r.record().limit_wait?.tries).toBe(2);
  });

  test("leaves nothing to send after a message of the queue, but the wait is recorded", async () => {
    const r = await opened();
    await r.holder.send("continue", "queue");
    fails(r);
    await ended(r);
    expect(waiting(r)).toEqual([]);
    expect(r.record().limit_wait).toMatchObject({ text: Words, tries: 1 });
  });

  test("a stop by the user leaves no wait", async () => {
    const r = await opened();
    await r.holder.send("fix it", "panel");
    await r.holder.interrupt();
    fails(r);
    await until(() => r.lines().some((l) => l.kind === "turn_end"));
    await r.holder.end("closed");
    expect(waiting(r)).toEqual([]);
    expect(r.record().limit_wait).toBeUndefined();
  });

  test("a reviewer keeps its holder and gets no wait: its owner repeats the turn", async () => {
    const r = await opened({ launch_fixed: true });
    await r.holder.send("review", "queue");
    fails(r);
    await until(() => r.record().status === "failed");
    expect(r.record().limit_wait).toBeUndefined();
    expect(r.exits).toEqual([]);
  });
});

test("the same note of several messages goes to the agent once, after the last of them", async () => {
  const r = await opened({ pending: [message("one", { note: LimitNote }), message("two", { note: LimitNote })] });
  expect(prompts(r)).toEqual([`one\n\ntwo\n\n${LimitNote}`]);
});

test("another error keeps the holder and loses the wait", async () => {
  const r = await opened({ limit_wait: { at: "2026-12-01T10:00:00Z", tries: 2 } });
  await r.holder.send("fix it", "panel");
  fails(r, "the model is not found");
  await until(() => r.record().status === "failed" && r.record().limit_wait === null);
  expect(r.exits).toEqual([]);
  expect(waiting(r)).toEqual([]);
});

test("a finished turn ends the wait", async () => {
  const r = await opened({ pending: [message("one")], limit_wait: { at: "2026-12-01T10:00:00Z", tries: 2 } });
  expect(r.record().limit_wait).toMatchObject({ tries: 2 });
  r.adapter.endTurn("stop");
  await until(() => r.record().status === "idle");
  expect(r.record().limit_wait).toBeNull();
});

test("a message that the adapter keeps for the next turn goes back too", async () => {
  const r = acpRig({ acp: { name: "ACP agent", steers: false } });
  let refuse = (_: Error) => {};
  r.fake.turn = () => new Promise<string>((_, reject) => (refuse = reject));
  await r.holder.start();
  await r.holder.send("fix it", "panel");
  await until(() => r.fake.seen.some((s) => s.method === "session/prompt"));
  await r.holder.send("the result of the review", "queue");
  refuse(new Error("usage limit reached"));
  await ended(r);
  expect(waiting(r)).toEqual([
    { text: "fix it", source: "panel" },
    { text: "the result of the review", source: "queue" },
  ]);
  expect(r.of("system").some((l) => l.code === "message_not_delivered")).toBe(false);
});

describe("adapter tri-state limit signal", () => {
  async function after(text: string, limit?: UsageLimit | null): Promise<AdapterRig> {
    const r = await opened();
    await r.holder.send("fix it", "panel");
    fails(r, text, limit);
    await until(() => r.record().status === "failed");
    return r;
  }

  test("explicit limit with resets_at records the reset time and returns pending message", async () => {
    const r = await after("Try again later", { resets_at: 1_798_000_000 });
    expect(r.record().limit_wait).toMatchObject({ text: "Try again later", resets_at: 1_798_000_000 });
    await until(() => waiting(r).length === 1);
  });

  test("explicit empty limit object triggers limit_wait even without limit words", async () => {
    const r = await after("stopped", {});
    expect(r.record().limit_wait).toMatchObject({ text: "stopped", tries: 1 });
  });

  test("explicit null suppresses LimitWords fallback; undefined falls back to LimitWords", async () => {
    expect((await after("rate limit of the server", null)).record().limit_wait).toBeUndefined();
    expect((await after(Words, undefined)).record().limit_wait).toMatchObject({ text: Words });
  });
});
