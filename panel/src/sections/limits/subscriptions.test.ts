import { render, screen, within } from "@testing-library/svelte";
import { beforeEach, describe, expect, test, vi } from "vitest";
import { button, openSection, press, testPage } from "../../fixtures/testing.ts";
import type { LimitHold, LimitProvider, LimitWindow, NodeLimits, PanelState } from "../../lib/types.ts";
import { makeProject, makeState } from "../board/testing.ts";
import { LimitHolds, LimitsCard } from "./index.ts";
import { holdsOf, subscriptionsOf } from "./subscriptions.ts";

testPage();
const NOW = Date.UTC(2026, 11, 16, 12);
beforeEach(() => void vi.setSystemTime(NOW));
const at = (hours: number) => new Date(NOW + hours * 36e5).toISOString();

const window = (used: number, more: Partial<LimitWindow> = {}): LimitWindow => ({
  id: "five_hour", state: "ok", used_percent: used, target_percent: 60, resets_at: at(2), window_seconds: 5 * 3600, started_at: at(-3), elapsed: 0.6, runs_out_at: null, ...more,
});
const provider = (id: string, account: string | null, fetched: number | null, ...windows: LimitWindow[]): LimitProvider => ({
  id, name: id, plan: null, source: null, status: "ok", reason: null, note: null, account, fetched_at: fetched === null ? null : at(fetched), state: null, windows,
});
const computer = (id: string, providers: LimitProvider[], { online = true, project = `${id}/p`, holds = [] }: { online?: boolean; project?: string | null; holds?: LimitHold[] } = {}): NodeLimits => ({
  node: { id, name: `pc-${id}`, online }, project, received_at: at(-1), limits: { warn_percent: 90, providers, holds },
});
const server = (...node_limits: NodeLimits[]): PanelState => ({ ...makeState([]), node_limits });
/** The provider, its first percent, its computers and the time of data from offline computers. */
const look = (state: PanelState) => subscriptionsOf(state)?.map(({ provider, computers, from }) => [provider.id, provider.windows[0]?.used_percent, computers.join("+"), from ?? null]);

describe("on the server", () => {
  test("the same account is one block with the newest values, another or an unknown one is its own", () => {
    const state = server(
      computer("a", [provider("claude", "x", -2, window(10)), provider("codex", null, -1, window(1)), provider("opencode", "k1", -1, window(5))]),
      computer("b", [provider("claude", "x", -1, window(20)), provider("codex", null, -1, window(1)), provider("opencode", "k2", -1, window(5))]),
    );
    expect(look(state)).toEqual([
      ["claude", 20, "pc-a+pc-b", null], ["codex", 1, "pc-a", null], ["codex", 1, "pc-b", null], ["opencode", 5, "pc-a", null], ["opencode", 5, "pc-b", null],
    ]);
  });

  test("the same fingerprint of another provider is another subscription", () => {
    expect(look(server(computer("a", [provider("claude", "x", -1, window(1)), provider("codex", "x", -1, window(2))])))).toHaveLength(2);
  });

  test("a provider without data gives way to one with data; without any data one line is left", () => {
    const none = provider("claude", null, null);
    expect(look(server(computer("a", [none]), computer("b", [provider("claude", "x", -1, window(7))])))).toEqual([["claude", 7, "pc-b", null]]);
    expect(look(server(computer("a", [none]), computer("b", [none])))).toEqual([["claude", undefined, "", null]]);
  });

  test("data only from offline computers has its time; one online computer with data takes it away", () => {
    const far = computer("a", [provider("claude", "x", -5, window(10))], { online: false });
    expect(look(server(far, computer("b", [provider("claude", "x", null)])))).toEqual([["claude", 10, "pc-a+pc-b", at(-5)]]);
    expect(look(server(far, computer("b", [provider("claude", "x", -6, window(9))])))).toEqual([["claude", 10, "pc-a+pc-b", null]]);
  });

  test("a window whose reset has passed has not started again", () => {
    const [one] = subscriptionsOf(server(computer("a", [provider("claude", "x", -9, window(80, { resets_at: at(-1) }), window(30, { id: "week" }))], { online: false })))!;
    expect(one!.provider.windows.map(({ state, used_percent }) => [state, used_percent])).toEqual([["idle", null], ["ok", 30]]);
  });

  test("one computer is not named, a second one without limits makes the name necessary", () => {
    const only = computer("a", [provider("claude", "x", -1, window(1))]);
    expect(look(server(only))![0]![2]).toBe("");
    const older = { ...server(only), projects: [makeProject({ node: { id: "a" } }), makeProject({ node: { id: "b" } })] };
    expect(look(older)![0]![2]).toBe("pc-a");
  });

  test("no computer sends limits: no card", async () => {
    await openSection(LimitsCard, {}, { mode: "server", state: () => server() });
    expect(screen.queryByText("Limits")).toBeNull();
  });
});

describe("the permission", () => {
  const hold: LimitHold = { provider: "claude", name: "Claude", at: at(-1), waiting: 1, windows: [{ id: "week", used_percent: 85, threshold_percent: 80, resets_at: at(5) }] };
  const region = (name: string) => screen.getByRole("region", { name: `Claude (${name}): paused at the limit` });

  test("each computer has its own, also for one subscription, and an error stands at its own button", async () => {
    const state = server(computer("a", [], { holds: [hold] }), computer("b", [], { holds: [hold] }));
    const allow = vi.fn(async () => "the settings are busy");
    render(LimitHolds, { holds: holdsOf(state), allow });
    await press("Allow the work", region("pc-b"));
    expect(allow).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ project: "b/p", provider: "claude" }));
    expect(within(region("pc-b")).getByRole("alert").textContent).toBe("the settings are busy");
    expect(within(region("pc-a")).queryByRole("alert")).toBeNull();
  });

  test("not while the computer is offline or has no project on the server", () => {
    const state = server(computer("a", [], { holds: [hold], online: false }), computer("b", [], { holds: [hold], project: null }), computer("c", [], { holds: [hold] }));
    render(LimitHolds, { holds: holdsOf(state), allow: async () => null });
    expect(["pc-a", "pc-b", "pc-c"].map((name) => button("Allow the work", region(name)).disabled)).toEqual([true, true, false]);
  });
});
