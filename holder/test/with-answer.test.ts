import { afterEach, describe, expect, test } from "bun:test";
import { type Ask, Withdrawn } from "../src/adapter";
import type { SessionRecord } from "../src/record";
import { type AcpRig, acpRig } from "./fake-acp";
import { type AdapterRig, rig, started, until } from "./helpers";

type AnyRig = Pick<AdapterRig, "holder" | "record" | "lines"> | Pick<AcpRig, "holder" | "record" | "lines">;
type Obj = Record<string, unknown>;

const rigs: AdapterRig[] = [];
afterEach(async () => {
  for (const r of rigs.splice(0)) {
    await r.stop();
    r.cleanup();
  }
});

const ColorAsk = (id = "ask_1"): Ask => ({
  id,
  kind: "question",
  text: "Which color?",
  options: ["Red", "Blue"],
  questions: [{ key: "q0", header: "Color", text: "Which color?", options: ["Red", "Blue"], multiple: false, custom: true }],
});

const TwoQuestionsAsk = (id = "ask_1"): Ask => ({
  id,
  kind: "question",
  text: "Which color?\nWhich size?",
  options: ["Red", "Blue"],
  questions: [
    { key: "q0", header: "Color", text: "Which color?", options: ["Red", "Blue"], multiple: false, custom: true },
    { key: "q1", header: "Size", text: "Which size?", options: ["S", "M"], multiple: false, custom: true },
  ],
});

const PermAsk = (id = "perm_1"): Ask => ({
  id,
  kind: "permission",
  text: "ls",
  options: ["once", "always", "reject"],
});

const amend = (r: AnyRig, id = "am1") => r.holder.command({ cmd: "send", text: `amendment ${id}`, source: "queue", id, with_answer: true });
const sendNow = (r: AnyRig) => r.holder.command({ cmd: "send_now" });
const answer = (r: AnyRig, reply: string | string[]) => r.holder.command({ cmd: "answer", ask_id: r.record().waiting_for!.id, reply });
const queued = (r: AnyRig) => (r.record().queued ?? []).map((m) => m.id);
const asked = (r: AnyRig, count = 1) =>
  until(() => r.lines().filter((l) => l.kind === "ask").length === count && r.record().status === "waiting" && r.record().waiting_for !== null);
const at = (r: AnyRig, line: Obj) => r.lines().findIndex((l) => Object.entries(line).every(([key, value]) => Bun.deepEquals(l[key], value)));
const turns = (r: AnyRig) => r.lines().filter((l) => l.kind === "turn_start").length;
const prompts = (r: AdapterRig) => r.adapter.sent.map((s) => s.text);

/** An adapter in a running turn that does not end by itself. */
async function working(record: Partial<SessionRecord> = {}): Promise<AdapterRig> {
  const r = rig({}, record);
  rigs.push(r);
  await started(r);
  await r.holder.send("go", "queue");
  await until(() => r.adapter.sent.length > 0);
  return r;
}

describe("an amendment during an ask", () => {
  test.each([
    ["question", ColorAsk(), ["Blue"], { reply: ["Blue"], text: undefined }],
    ["permission", PermAsk(), "once", { reply: "once", text: undefined }],
  ] as [string, Ask, string | string[], { reply: string | string[]; text?: string }][])(
    "leaves the %s open and follows its answer in the same turn",
    async (_, askObj, reply, expected) => {
      const r = await working();
      const ask = r.adapter.ask(askObj);
      await asked(r);

      expect(await amend(r)).toEqual({ ok: true, held: true });
      expect(r.record()).toMatchObject({ status: "waiting", queued: [{ id: "am1", text: "amendment am1", source: "queue", with_answer: true }] });
      expect(prompts(r)).toEqual(["go"]);

      expect(await answer(r, reply)).toEqual({ ok: true });
      expect(await ask).toEqual(expected);
      await until(() => queued(r).length === 0);
      expect(prompts(r)).toEqual(["go", "amendment am1"]);
      expect(at(r, { kind: "user", messages: ["am1"] })).toBeGreaterThan(at(r, { kind: "answer" }));
      expect(at(r, { kind: "answer" })).toBeGreaterThan(-1);
      expect(turns(r)).toBe(1);
    },
  );

  test("goes after the user's own text, which is the answer", async () => {
    const r = await working();
    const ask = r.adapter.ask(ColorAsk());
    await asked(r);
    await amend(r, "am1");
    await amend(r, "am2");
    await r.holder.send("green", "panel");
    expect(await ask).toEqual({ reply: [], text: "green" });
    await until(() => queued(r).length === 0);
    expect(prompts(r)).toEqual(["go", "amendment am1", "amendment am2"]);
  });

  test("goes before the user's own text that replaces several questions", async () => {
    const r = await working();
    const ask = r.adapter.ask(TwoQuestionsAsk());
    await asked(r);
    await amend(r);
    await r.holder.send("do it another way", "panel");
    expect(await ask).toEqual({ reply: [], text: Withdrawn });
    expect(prompts(r)).toEqual(["go", "amendment am1", "do it another way"]);
    expect(r.lines().find((l) => l.kind === "answer")).toMatchObject({ reply: "cancel" });
    expect(at(r, { kind: "user", text: "do it another way", source: "panel" })).toBeGreaterThan(-1);
    expect(turns(r)).toBe(1);
  });

  test("goes with another message of the queue, which withdraws the question", async () => {
    const r = await working();
    const ask = r.adapter.ask(ColorAsk());
    await asked(r);
    await amend(r);
    await r.holder.send("nobody will answer", "queue");
    expect(await ask).toEqual({ reply: [], text: Withdrawn });
    expect(prompts(r)).toEqual(["go", "amendment am1", "nobody will answer"]);
  });

  test("goes when the agent itself drops the ask", async () => {
    const r = await working();
    const askObj = PermAsk("p1");
    void r.adapter.ask(askObj);
    await asked(r);
    await amend(r);
    r.adapter.sink?.answered(askObj.id, "cancel");
    await until(() => prompts(r).includes("amendment am1"));
    expect(turns(r)).toBe(1);
  });

  test("waits for the answer to the next question too", async () => {
    const r = await working();
    const first = r.adapter.ask(ColorAsk("q1"));
    await asked(r);
    await amend(r);
    void first.then(() => {
      void r.adapter.ask(ColorAsk("q2"));
    });
    await answer(r, ["Red"]);
    await asked(r, 2);
    await Bun.sleep(30);
    expect(prompts(r)).toEqual(["go"]);
    expect(queued(r)).toEqual(["am1"]);
    await answer(r, ["Blue"]);
    await until(() => prompts(r).includes("amendment am1"));
  });

  test("starts the next turn when the user stops this one", async () => {
    const r = await working();
    r.adapter.interruptHandler = async () => {
      r.adapter.endTurn("interrupted");
    };
    void r.adapter.ask(ColorAsk());
    await asked(r);
    await amend(r);
    await r.holder.interrupt();
    await until(() => prompts(r).length === 2 && queued(r).length === 0);
    expect(prompts(r)[1]).toBe("amendment am1");
    expect(turns(r)).toBe(2);
    expect(at(r, { kind: "user", messages: ["am1"] })).toBeGreaterThan(-1);
  });

  test("the user cannot take it back", async () => {
    const r = await working();
    void r.adapter.ask(ColorAsk());
    await asked(r);
    await amend(r);
    expect((await r.holder.command({ cmd: "unsend", id: "am1" })).ok).toBe(false);
    expect(queued(r)).toEqual(["am1"]);
  });

  test("without an ask it goes into the turn at once", async () => {
    const r = await working();
    expect(await amend(r)).toEqual({ ok: true });
    expect(prompts(r)).toEqual(["go", "amendment am1"]);
    expect(at(r, { kind: "user", messages: ["am1"] })).toBeGreaterThan(-1);
  });
});

describe("an amendment stays in the record", () => {
  test("while it is on its way, until the agent has accepted it", async () => {
    const r = await working();
    void r.adapter.ask(ColorAsk());
    await asked(r);
    let accept = () => {};
    r.adapter.sendHandler = () => new Promise<void>((resolve) => (accept = resolve));
    await amend(r);
    expect(await answer(r, ["Red"])).toEqual({ ok: true });
    await until(() => prompts(r).length === 2);
    await Bun.sleep(30);
    expect(queued(r)).toEqual(["am1"]);
    expect(at(r, { kind: "user", messages: ["am1"] })).toBe(-1);
    accept();
    await until(() => queued(r).length === 0);
    expect(at(r, { kind: "user", messages: ["am1"] })).toBeGreaterThan(-1);
  });

  test("when the agent refuses it after the answer: it starts the next turn", async () => {
    const r = await working();
    void r.adapter.ask(ColorAsk());
    await asked(r);
    let fail = true;
    r.adapter.sendHandler = async () => {
      if (fail) {
        throw new Error("busy");
      }
    };
    await amend(r);
    expect(await answer(r, ["Red"])).toEqual({ ok: true });
    await until(() => prompts(r).length === 2);
    await Bun.sleep(30);
    expect(queued(r)).toEqual(["am1"]);
    fail = false;
    r.adapter.endTurn("stop");
    await until(() => turns(r) === 2 && queued(r).length === 0);
    expect(prompts(r).at(-1)).toBe("amendment am1");
  });

  test("when the agent is gone: the next holder has it", async () => {
    const r = await working();
    void r.adapter.ask(ColorAsk());
    await asked(r);
    await amend(r);
    r.serverExit(1, "killed");
    await until(() => r.exits.length > 0);
    expect(r.record()).toMatchObject({ queued: [], pending: [{ id: "am1", with_answer: true }] });
  });

  const message = { id: "am1", text: "amendment am1", source: "queue", with_answer: true };
  test.each([
    ["in both lists", { queued: [message], pending: [message] }],
    ["twice in the queue", { queued: [message, message], pending: [] }],
  ])("of a killed holder, and goes once to the agent of the next one: %s", async (_, left) => {
    const r = rig({}, left);
    rigs.push(r);
    await started(r);
    expect(prompts(r)).toEqual(["amendment am1"]);
    expect(r.record()).toMatchObject({ queued: [], pending: [] });
  });
});

test("an agent that takes nothing in mid-turn gets the amendment after the answer in its next turn", async () => {
  const r: AcpRig = acpRig({ acp: { name: "ACP agent", steers: false } });
  let end = () => {};
  const ended = new Promise<void>((resolve) => (end = resolve));
  let result: unknown;
  r.fake.turn = async (agent, prompt) => {
    if (prompt === "go") {
      result = (
        await agent.request("elicitation/create", {
          mode: "form",
          message: "Which?",
          requestedSchema: {
            type: "object",
            properties: {
              db: { type: "string", description: "Which?", enum: ["pg"], enumNames: ["Postgres"] },
            },
          },
        })
      ).result;
      await ended;
    }
    return "end_turn";
  };
  await r.holder.start();
  await r.holder.send("go", "queue");
  await asked(r);
  expect(await amend(r, "am1")).toEqual({ ok: true, held: true });
  await answer(r, ["Postgres"]);
  await until(() => result !== undefined);
  expect(await amend(r, "am2")).toEqual({ ok: true, held: true });
  expect(result).toMatchObject({ action: "accept", content: { db: "pg" } });
  expect(queued(r)).toEqual(["am1", "am2"]);
  expect(r.fake.prompts()).toEqual(["go"]);
  end();
  await until(() => r.fake.prompts().length === 2 && queued(r).length === 0);
  expect(r.fake.prompts()[1]).toBe("amendment am1\n\namendment am2");
  expect(at(r, { kind: "user", messages: ["am1", "am2"] })).toBeGreaterThan(-1);
  await r.holder.end("test");
});

describe("send now", () => {
  test("withdraws the open question and the parallel ones", async () => {
    const r = await working();
    const first = r.adapter.ask(ColorAsk("q1"));
    let second: Promise<{ reply: string | string[]; text?: string }> | null = null;
    r.adapter.replyHandler = async (ask) => {
      if (ask.id === "q1") {
        second = r.adapter.ask(PermAsk("p1"));
      }
    };
    await asked(r);
    await amend(r);
    expect(await sendNow(r)).toEqual({ ok: true });
    expect(await first).toEqual({ reply: [], text: Withdrawn });
    expect(await second!).toEqual({ reply: "reject", text: undefined });
    await until(() => queued(r).length === 0);
    expect(prompts(r)).toEqual(["go", "amendment am1"]);
    expect(turns(r)).toBe(1);
  });

  test("rejects an open permission without the words of the message", async () => {
    const r = await working();
    const ask = r.adapter.ask(PermAsk());
    await asked(r);
    await amend(r);
    await sendNow(r);
    expect(await ask).toEqual({ reply: "reject", text: undefined });
    await until(() => prompts(r).includes("amendment am1"));
  });

  test("stops the running turn; a second press during the stop changes nothing", async () => {
    const r = await working();
    r.adapter.midTurn = "never";
    r.adapter.interruptHandler = async () => {};
    await r.holder.send("one", "panel");
    await r.holder.send("two", "panel");
    expect(await sendNow(r)).toEqual({ ok: true });
    expect(await sendNow(r)).toEqual({ ok: true });
    expect(r.adapter.interrupts).toBe(1);
    r.adapter.endTurn("interrupted");
    await until(() => prompts(r).length === 2);
    expect(prompts(r)[1]).toBe("one\n\ntwo");
    expect(r.lines().find((l) => l.kind === "turn_end")).toMatchObject({ reason: "interrupted" });
  });

  test("is refused when nothing waits", async () => {
    const r = await working();
    void r.adapter.ask(ColorAsk());
    await asked(r);
    expect((await sendNow(r)).ok).toBe(false);
    expect(r.record().status).toBe("waiting");
    expect(r.adapter.interrupts).toBe(0);
  });

  test("is refused during a compaction, and an amendment waits for its end", async () => {
    let compacted = () => {};
    const r = await working({ window: 100_000 });
    r.adapter.compactHandler = () =>
      new Promise<{ after?: number }>((resolve) => {
        compacted = () => resolve({});
      });
    r.adapter.sink?.part({
      kind: "usage",
      id: "u1",
      input: 150_000,
      output: 1,
      reasoning: 0,
      cache_read: 0,
      cache_write: 0,
      cost: 0,
      context: 150_000,
    });
    r.adapter.endTurn("stop");
    await until(() => r.record().compacting === true);
    expect(await amend(r)).toEqual({ ok: true, held: true });
    expect((await sendNow(r)).ok).toBe(false);
    expect(r.adapter.interrupts).toBe(0);
    expect(queued(r)).toEqual(["am1"]);
    compacted();
    await until(() => prompts(r).at(-1) === "amendment am1" && queued(r).length === 0);
  });
});
