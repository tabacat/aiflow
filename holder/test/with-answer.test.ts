import { afterEach, describe, expect, test } from "bun:test";
import { Withdrawn } from "../src/adapter";
import type { SessionRecord } from "../src/record";
import { rig, type Rig, started, until } from "./fake";
import { type AcpRig, acpRig } from "./fake-acp";
import { claudeRig, type ClaudeRig, type Turn } from "./fake-claude";

type AnyRig = Pick<ClaudeRig, "holder" | "record" | "lines">;
type Obj = Record<string, unknown>;

const S = "ses_new";
const servers: Rig[] = [];
const holders: AnyRig[] = [];
afterEach(async () => {
  for (const r of servers.splice(0)) {
    r.fake.stop();
  }
  for (const r of holders.splice(0)) {
    await r.holder.end("test");
  }
});

const Color = { questions: [{ question: "Which color?", header: "Color", options: [{ label: "Red" }, { label: "Blue" }], multiSelect: false }] };
const chosen = (color: string) => ({ behavior: "allow", updatedInput: { ...Color, answers: { "Which color?": color } } });
const Withdrawal = { behavior: "deny", message: Withdrawn };

const amend = (r: AnyRig, id = "am1") => r.holder.command({ cmd: "send", text: `amendment ${id}`, source: "queue", id, with_answer: true });
const sendNow = (r: AnyRig) => r.holder.command({ cmd: "send_now" });
const answer = (r: AnyRig, reply: string | string[]) => r.holder.command({ cmd: "answer", ask_id: r.record().waiting_for!.id, reply });
const queued = (r: AnyRig) => (r.record().queued ?? []).map((m) => m.id);
const asked = (r: AnyRig, count = 1) =>
  until(() => r.lines().filter((l) => l.kind === "ask").length === count && r.record().status === "waiting" && r.record().waiting_for !== null);
const at = (r: AnyRig, line: Obj) => r.lines().findIndex((l) => Object.entries(line).every(([key, value]) => Bun.deepEquals(l[key], value)));
const turns = (r: AnyRig) => r.lines().filter((l) => l.kind === "turn_start").length;

/** Claude Code in a turn that does not end by itself. */
async function claude(turn: Turn = (cli) => cli.init(), record: Partial<SessionRecord> = {}): Promise<ClaudeRig> {
  const r = claudeRig({}, record);
  holders.push(r);
  r.fake.turn = turn;
  await r.holder.start();
  await r.holder.send("go", "queue");
  await until(() => r.fake.prompts.length > 0);
  return r;
}

/** opencode 2 in a turn, with an open question. */
async function opencode(): Promise<Rig> {
  const r = rig(2);
  servers.push(r);
  await started(r);
  await r.holder.send("go", "queue");
  const fields = [{ key: "q0", type: "string", title: "Color", description: "Which color?", options: [{ value: "Red", label: "Red" }] }];
  r.fake.push({ type: "form.created", data: { form: { id: "frm_1", sessionID: S, fields } } });
  await asked(r);
  return r;
}
const prompts = (r: Rig) => r.fake.calls("POST", `/api/session/${S}/prompt`).map((c) => (c.body as { text: string }).text);

describe("an amendment during an ask", () => {
  test.each([
    ["question", "AskUserQuestion", Color, ["Blue"], chosen("Blue")],
    ["permission", "Bash", { command: "ls" }, "once", { behavior: "allow", updatedInput: { command: "ls" } }],
  ] as [string, string, Obj, string | string[], Obj][])("leaves the %s open and follows its answer in the same turn", async (_, tool, input, reply, result) => {
    const r = await claude();
    const ask = r.fake.ask(tool, input);
    await asked(r);

    expect(await amend(r)).toEqual({ ok: true, held: true });
    expect(r.record()).toMatchObject({ status: "waiting", queued: [{ id: "am1", text: "amendment am1", source: "queue", with_answer: true }] });
    expect(r.fake.prompts).toEqual(["go"]);

    expect(await answer(r, reply)).toEqual({ ok: true });
    expect(await ask).toEqual(result);
    await until(() => queued(r).length === 0);
    expect(r.fake.prompts).toEqual(["go", "amendment am1"]);
    expect(at(r, { kind: "user", messages: ["am1"] })).toBeGreaterThan(at(r, { kind: "answer" }));
    expect(at(r, { kind: "answer" })).toBeGreaterThan(-1);
    expect(turns(r)).toBe(1);
  });

  test("goes after the user's own text, which is the answer", async () => {
    const r = await claude();
    const ask = r.fake.ask("AskUserQuestion", Color);
    await asked(r);
    await amend(r, "am1");
    await amend(r, "am2");
    await r.holder.send("green", "panel");
    expect(await ask).toEqual(chosen("green"));
    await until(() => queued(r).length === 0);
    expect(r.fake.prompts).toEqual(["go", "amendment am1", "amendment am2"]);
  });

  test("goes before the user's own text that replaces several questions", async () => {
    const r = await claude();
    const [color] = Color.questions;
    const ask = r.fake.ask("AskUserQuestion", { questions: [color, { ...color, question: "Which size?", header: "Size" }] });
    await asked(r);
    await amend(r);
    await r.holder.send("do it another way", "panel");
    expect(await ask).toEqual(Withdrawal);
    expect(r.fake.prompts).toEqual(["go", "amendment am1", "do it another way"]);
    expect(r.lines().find((l) => l.kind === "answer")).toMatchObject({ reply: "cancel" });
    expect(at(r, { kind: "user", text: "do it another way", source: "panel" })).toBeGreaterThan(-1);
    expect(turns(r)).toBe(1);
  });

  test("goes with another message of the queue, which withdraws the question", async () => {
    const r = await claude();
    const ask = r.fake.ask("AskUserQuestion", Color);
    await asked(r);
    await amend(r);
    await r.holder.send("nobody will answer", "queue");
    expect(await ask).toEqual(Withdrawal);
    expect(r.fake.prompts).toEqual(["go", "amendment am1", "nobody will answer"]);
  });

  test("goes when the agent itself drops the ask", async () => {
    const r = await claude();
    const abort = new AbortController();
    void r.fake.ask("Bash", { command: "ls" }, { signal: abort.signal });
    await asked(r);
    await amend(r);
    abort.abort();
    await until(() => r.fake.prompts.includes("amendment am1"));
    expect(turns(r)).toBe(1);
  });

  test("waits for the answer to the next question too", async () => {
    const r = await claude();
    void r.fake.ask("AskUserQuestion", Color);
    void r.fake.ask("AskUserQuestion", Color);
    await asked(r);
    await amend(r);
    await answer(r, ["Red"]);
    await asked(r, 2);
    await Bun.sleep(30);
    expect(r.fake.prompts).toEqual(["go"]);
    expect(queued(r)).toEqual(["am1"]);
    await answer(r, ["Blue"]);
    await until(() => r.fake.prompts.includes("amendment am1"));
  });

  test("starts the next turn when the user stops this one", async () => {
    const r = await claude();
    void r.fake.ask("AskUserQuestion", Color);
    await asked(r);
    await amend(r);
    await r.holder.interrupt();
    await until(() => r.fake.prompts.length === 2 && queued(r).length === 0);
    expect(r.fake.prompts[1]).toBe("amendment am1");
    expect(turns(r)).toBe(2);
    expect(at(r, { kind: "user", messages: ["am1"] })).toBeGreaterThan(-1);
  });

  test("the user cannot take it back", async () => {
    const r = await claude();
    void r.fake.ask("AskUserQuestion", Color);
    await asked(r);
    await amend(r);
    expect((await r.holder.command({ cmd: "unsend", id: "am1" })).ok).toBe(false);
    expect(queued(r)).toEqual(["am1"]);
  });

  test("without an ask it goes into the turn at once", async () => {
    const r = await claude();
    expect(await amend(r)).toEqual({ ok: true });
    expect(r.fake.prompts).toEqual(["go", "amendment am1"]);
    expect(at(r, { kind: "user", messages: ["am1"] })).toBeGreaterThan(-1);
  });
});

describe("an amendment stays in the record", () => {
  test("while it is on its way, until the agent has accepted it", async () => {
    const r = await opencode();
    let accept = () => {};
    r.fake.on("POST", `/api/session/${S}/prompt`, () => new Promise((resolve) => (accept = () => resolve({}))));
    await amend(r);
    expect(await answer(r, ["Red"])).toEqual({ ok: true }); // the answer does not wait for the amendment
    await until(() => prompts(r).length === 2);
    await Bun.sleep(30);
    expect(queued(r)).toEqual(["am1"]);
    expect(at(r, { kind: "user", messages: ["am1"] })).toBe(-1);
    accept();
    await until(() => queued(r).length === 0);
    expect(at(r, { kind: "user", messages: ["am1"] })).toBeGreaterThan(-1);
  });

  test("when the agent refuses it after the answer: it starts the next turn", async () => {
    const r = await opencode();
    r.fake.on("POST", `/api/session/${S}/prompt`, () => new Response("busy", { status: 500 }));
    await amend(r);
    expect(await answer(r, ["Red"])).toEqual({ ok: true });
    await until(() => prompts(r).length === 2);
    await Bun.sleep(30);
    expect(queued(r)).toEqual(["am1"]);
    r.fake.on("POST", `/api/session/${S}/prompt`, () => ({}));
    r.fake.push({ type: "session.execution.succeeded", data: { sessionID: S } });
    await until(() => turns(r) === 2 && queued(r).length === 0);
    expect(prompts(r).at(-1)).toBe("amendment am1");
  });

  test("when the agent is gone: the next holder has it", async () => {
    const r = await opencode();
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
    const r = rig(2, {}, left);
    servers.push(r);
    await started(r);
    expect(prompts(r)).toEqual(["amendment am1"]);
    expect(r.record()).toMatchObject({ queued: [], pending: [] });
    expect(at(r, { kind: "user", messages: ["am1"] })).toBeGreaterThan(-1);
  });
});

test("an agent that takes nothing in mid-turn gets the amendment after the answer in its next turn", async () => {
  const r: AcpRig = acpRig({ acp: { name: "ACP agent", steers: false } });
  holders.push(r);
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
  expect(await amend(r, "am2")).toEqual({ ok: true, held: true }); // the turn runs: it waits as well
  expect(result).toMatchObject({ action: "accept", content: { db: "pg" } });
  expect(queued(r)).toEqual(["am1", "am2"]);
  expect(r.fake.prompts()).toEqual(["go"]);
  end();
  await until(() => r.fake.prompts().length === 2 && queued(r).length === 0);
  expect(r.fake.prompts()[1]).toBe("amendment am1\n\namendment am2");
  expect(at(r, { kind: "user", messages: ["am1", "am2"] })).toBeGreaterThan(-1);
});

describe("send now", () => {
  test("withdraws the open question and the parallel ones", async () => {
    const r = await claude();
    const first = r.fake.ask("AskUserQuestion", Color);
    const second = r.fake.ask("Bash", { command: "ls" });
    await asked(r);
    await amend(r);
    expect(await sendNow(r)).toEqual({ ok: true });
    expect(await first).toEqual(Withdrawal);
    expect(await second).toMatchObject({ behavior: "deny" });
    await until(() => queued(r).length === 0);
    expect(r.fake.prompts).toEqual(["go", "amendment am1"]);
    expect(turns(r)).toBe(1);
  });

  test("rejects an open permission without the words of the message", async () => {
    const r = await claude();
    const ask = r.fake.ask("Bash", { command: "ls" });
    await asked(r);
    await amend(r);
    await sendNow(r);
    expect(await ask).toEqual({ behavior: "deny", message: "The user declined this call." });
    await until(() => r.fake.prompts.includes("amendment am1"));
  });

  test("stops the running turn; a second press during the stop changes nothing", async () => {
    const r = await claude();
    const stop = r.fake.onInterrupt;
    r.fake.onInterrupt = () => {}; // the agent needs time to stop
    await r.holder.send("one", "panel");
    await r.holder.send("two", "panel");
    expect(await sendNow(r)).toEqual({ ok: true });
    expect(await sendNow(r)).toEqual({ ok: true });
    expect(r.fake.interrupts).toBe(1);
    stop();
    await until(() => r.fake.prompts.length === 2);
    expect(r.fake.prompts[1]).toBe("one\n\ntwo");
    expect(r.lines().find((l) => l.kind === "turn_end")).toMatchObject({ reason: "interrupted" });
  });

  test("is refused when nothing waits", async () => {
    const r = await claude();
    void r.fake.ask("AskUserQuestion", Color);
    await asked(r);
    expect((await sendNow(r)).ok).toBe(false);
    expect(r.record().status).toBe("waiting");
    expect(r.fake.interrupts).toBe(0);
  });

  test("is refused during a compaction, and an amendment waits for its end", async () => {
    let compacted = () => {};
    const r = await claude(
      (cli, prompt) => {
        if (prompt === "/compact") {
          compacted = () => cli.result();
          return;
        }
        cli.init();
        if (prompt === "go") {
          cli.text("a", undefined, { input_tokens: 150_000, output_tokens: 1 });
          cli.result();
        }
      },
      { window: 100_000 },
    );
    await until(() => r.fake.prompts.includes("/compact"));
    expect(await amend(r)).toEqual({ ok: true, held: true });
    expect((await sendNow(r)).ok).toBe(false);
    expect(r.fake.interrupts).toBe(0);
    expect(queued(r)).toEqual(["am1"]);
    compacted();
    await until(() => r.fake.prompts.at(-1) === "amendment am1" && queued(r).length === 0);
  });
});
