import { describe, expect, test } from "vitest";
import type { Task } from "../../../lib/types.ts";
import type { ShownHold } from "../../limits/index.ts";
import { makeProject, makeTask } from "../testing.ts";
import { accessOf } from "./access.ts";
import { chatStrip } from "./chatStrip.ts";

const local = accessOf("local");
const server = accessOf("server", makeProject({ chats: true }));
const SESSION = { id: "s1" } as Task["session"];
const PR = { pr: 5, pr_url: "https://example.com/pull/5" };
const hold = (key: string, node?: string): ShownHold => ({ provider: "claude", name: "Claude", at: "", windows: [], waiting: 1, key, ...(node && { node }) });
const AT_LIMIT = { limit_hold: { provider: "claude", role: "worker", at: "" } };

const of = (fields: Partial<Task>, more: { current?: boolean; holds?: ShownHold[]; node?: string; access?: typeof local } = {}) =>
  chatStrip(makeTask("search", { session: SESSION, ...fields }), more.access ?? local, { current: more.current ?? true, holds: more.holds ?? [], node: more.node });

const goal = (state: string): Partial<Task> => ({ kind: "goal", state: "goal_working", needs: "which way?", goal_info: { state, round: 1, max: 3 } as Task["goal_info"] });

describe.each([["local", local], ["server", server]])("the strip in the chat of a task, %s", (_, access) => {
  test("a task that needs nothing has none", () => {
    expect(of({}, { access })).toBeNull();
    expect(of({ needs: "answer the question in the chat" }, { access })).toBeNull();
  });

  test.each(["merged", "done", "cancelled", "answered"] as const)("a %s task has none", (state) => {
    expect(of({ state, needs: "x", hold: { at: "", reason: "" } }, { access })).toBeNull();
  });

  test("a plan that waits for approval has the button and the link to the PR", () => {
    expect(of({ state: "plan_review", needs: "approve", ...PR }, { access })).toMatchObject({ actions: ["approve"], pr: true });
  });

  test("the questions of a plan leave no strip in the current chat, and show Answer + PR from another session", () => {
    const fields: Partial<Task> = { state: "plan_review", needs: "answer", questions: ["Which way?"], ...PR };
    expect(of(fields, { access })).toBeNull();
    expect(of(fields, { access, current: false })).toMatchObject({ actions: ["answer"], pr: true });
    expect(of({ ...fields, hold: { at: "", reason: "" } }, { access })).toMatchObject({ resume: true, actions: [], pr: false });
  });

  test("another session of the task leads to the current one", () => {
    expect(of({ needs: "look" }, { access, current: false })).toMatchObject({ actions: ["open"] });
  });

  test.each(["ready", "in_review"] as const)("a %s task that needs the user has the link to the PR", (state) => {
    expect(of({ state, needs: "approve the PR", ...PR }, { access })).toMatchObject({ pr: true, actions: [] });
    expect(of({ state, ...PR }, { access })).toBeNull();
  });

  test("a paused task can be resumed, also when nothing else is needed", () => {
    expect(of({ hold: { at: "", reason: "" } }, { access })).toMatchObject({ resume: true, actions: [] });
  });

  test("a goal that needs the user has its own buttons", () => {
    expect(of(goal("human"), { access })).toMatchObject({ goal: { id: "search" }, actions: [] });
    expect(of(goal("out"), { access })?.goal).toBeTruthy();
    expect(of(goal("waiting"), { access })).toBeNull();
  });
});

test("protected paths are allowed only in the local panel", () => {
  const fields: Partial<Task> = { state: "needs_human", needs: "protected path", asks_paths: true };
  expect(of(fields)).toMatchObject({ actions: ["retry", "paths"] });
  expect(of(fields, { access: server })).toMatchObject({ actions: ["retry"] });
});

test("the limit of the local panel is found by the provider", () => {
  expect(of(AT_LIMIT, { holds: [hold("claude")] })?.limit?.key).toBe("claude");
  expect(of(AT_LIMIT)).toBeNull();
});

test("on the server the limit is that of the computer of the project", () => {
  const holds = [hold("a claude", "a"), hold("b claude", "b")];
  expect(of(AT_LIMIT, { access: server, holds, node: "b" })?.limit?.key).toBe("b claude");
  expect(of(AT_LIMIT, { access: server, holds, node: "c" })).toBeNull();
});
