import { afterEach, describe, expect, test } from "bun:test";
import { type AdapterRig, rig, started, until } from "./helpers";

const rigs: AdapterRig[] = [];
afterEach(async () => {
  for (const r of rigs.splice(0)) {
    await r.stop();
    r.cleanup();
  }
});

/** A fake adapter in a running turn. */
async function busy(midTurn?: "reported" | "never"): Promise<AdapterRig> {
  const r = rig();
  r.adapter.midTurn = midTurn;
  rigs.push(r);
  await started(r);
  await r.holder.send("go", "queue");
  return r;
}

const tool = (r: AdapterRig, id: string) =>
  r.adapter.sink?.part({ kind: "tool", id, name: "shell", title: id, input: { command: id }, status: "running" });
const toolEnd = (r: AdapterRig, id: string) =>
  r.adapter.sink?.part({ kind: "tool", id, name: "shell", title: id, input: { command: id }, status: "done", output: "x" });
const running = (r: AdapterRig) => r.lines().filter((l) => l.kind === "tool" && l.status === "running").length;
const prompts = (r: AdapterRig) => r.adapter.sent.map((s) => s.text);
const queued = (r: AdapterRig) => (r.record().queued ?? []).map((m) => m.text);
const said = (r: AdapterRig) => r.lines().filter((l) => l.kind === "user").map((l) => l.text);
const turns = (r: AdapterRig) => r.lines().filter((l) => l.kind === "turn_start").length;

describe("a message of the user during a turn", () => {
  test("waits until all tools of the step have ended", async () => {
    const r = await busy();
    tool(r, "a");
    tool(r, "b");
    await until(() => running(r) === 2);
    await r.holder.send("also this", "panel");
    await until(() => queued(r).length === 1);
    toolEnd(r, "a");
    await until(() => r.lines().some((l) => l.kind === "tool" && l.status === "done"));
    expect(prompts(r)).toEqual(["go"]);
    expect(said(r)).toEqual(["go"]);
    toolEnd(r, "b");
    await until(() => said(r).length === 2);
    expect(prompts(r)).toEqual(["go", "also this"]);
    expect(turns(r)).toBe(1);
    await until(() => queued(r).length === 0);
  });

  test("starts the next turn when the turn has no more tools; the session is not idle between them", async () => {
    const r = await busy();
    await r.holder.send("one", "panel");
    await r.holder.send("two", "panel");
    await until(() => queued(r).length === 2);
    r.adapter.endTurn("interrupted");
    await until(() => prompts(r).length === 2);
    expect(prompts(r)).toEqual(["go", "one\n\ntwo"]);
    expect(turns(r)).toBe(2);
    await until(() => queued(r).length === 0);
    expect(r.record().status).toBe("running");
  });

  test("the user takes it back, but not after it has gone", async () => {
    const r = await busy();
    tool(r, "a");
    await until(() => running(r) === 1);
    await r.holder.send("wrong", "panel");
    await r.holder.send("right", "panel");
    await until(() => queued(r).length === 2);
    const [wrong, right] = r.record().queued!;
    expect(await r.holder.command({ cmd: "unsend", id: wrong.id })).toEqual({ ok: true, text: "wrong" });
    toolEnd(r, "a");
    await until(() => said(r).length === 2);
    expect(prompts(r)).toEqual(["go", "right"]);
    expect((await r.holder.command({ cmd: "unsend", id: right.id })).ok).toBe(false);
  });

  test("a message that the running turn refuses goes after it", async () => {
    const r = await busy();
    tool(r, "a");
    await until(() => running(r) === 1);
    await r.holder.send("also", "panel");
    let fail = true;
    r.adapter.sendHandler = async () => {
      if (fail) {
        throw new Error("busy");
      }
    };
    toolEnd(r, "a");
    await until(() => prompts(r).length === 2);
    await until(() => queued(r).length === 1);
    fail = false;
    r.adapter.endTurn("interrupted");
    await until(() => turns(r) === 2);
    expect(said(r)).toEqual(["go", "also"]);
  });

  test("what waits when the agent is gone stays in the record", async () => {
    const r = await busy();
    await r.holder.send("later", "panel");
    r.serverExit(1, "killed");
    await until(() => r.exits.length > 0);
    expect(r.record()).toMatchObject({ pending: [{ text: "later", source: "panel" }], queued: [] });
  });

  test("what waited in a holder that was killed goes first to the agent of the next one", async () => {
    const message = (text: string) => ({ id: text, text, source: "panel" });
    const r = rig({}, { queued: [message("earlier")], pending: [message("later")] });
    rigs.push(r);
    await started(r);
    expect(prompts(r)).toEqual(["earlier\n\nlater"]);
    expect(r.record()).toMatchObject({ pending: [], queued: [] });
  });
});

describe("reported mid-turn and background wait", () => {
  test("midTurn reported holds queued messages until sink.free() is called", async () => {
    const r = await busy("reported");
    await r.holder.send("also", "panel");
    tool(r, "a");
    toolEnd(r, "a");
    await Bun.sleep(20);
    expect(prompts(r)).toEqual(["go"]);
    await r.adapter.sink?.free();
    expect(prompts(r)).toEqual(["go", "also"]);
    expect(said(r)).toEqual(["go", "also"]);
  });

  test("while the turn only waits for a background task, a message goes at once", async () => {
    const r = await busy("reported");
    r.adapter.waitsHandler = () => true;
    await r.holder.send("meanwhile", "panel");
    await until(() => prompts(r).length === 2);
    expect(queued(r)).toEqual([]);
  });
});
