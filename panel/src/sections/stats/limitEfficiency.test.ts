import { fireEvent, render, screen } from "@testing-library/svelte";
import { describe, expect, test } from "vitest";
import { testPage } from "../../fixtures/testing.ts";
import ProviderCards from "../limits/ProviderCards.svelte";
import type { Subscription } from "../limits/subscriptions.ts";
import LimitEfficiency, { type LimitEfficiencyData } from "./LimitEfficiency.svelte";

testPage();

const sampleData: LimitEfficiencyData = {
  min_percent: 5,
  summary: [
    {
      provider: "claude",
      provider_name: "Claude",
      plan: "Max",
      window: "five_hour",
      windows_count: 4,
      median_cost_per_percent: 1.84,
      median_tokens_no_cache_per_percent: 112_000,
      median_tokens_all_per_percent: 1_950_000,
      current_used_percent: 38,
      current_cost_per_percent: 1.91,
      current_tokens_no_cache_per_percent: 118_000,
      models: [{ model: "claude-opus-4-6", share: 0.72 }],
    },
    {
      provider: "codex",
      provider_name: "Codex",
      plan: "Pro",
      window: "week",
      windows_count: 2,
      median_cost_per_percent: null,
      median_tokens_no_cache_per_percent: 145_000,
      median_tokens_all_per_percent: 1_120_000,
      current_used_percent: 22,
      current_cost_per_percent: null,
      current_tokens_no_cache_per_percent: 150_000,
      models: [{ model: "gpt-5.4", share: 1 }],
    },
  ],
  windows: [
    {
      provider: "claude",
      provider_name: "Claude",
      plan: "Max",
      window: "five_hour",
      started_at: "2027-01-15T09:00:00+00:00",
      resets_at: "2027-01-15T14:00:00+00:00",
      current: true,
      used_percent: 38,
      tokens_no_cache: 4_484_000,
      tokens_all: 76_100_000,
      cost: 72.58,
      cost_per_percent: 1.91,
      tokens_no_cache_per_percent: 118_000,
      tokens_all_per_percent: 2_002_632,
      unexplained_percent: 6.5,
      models: [{ model: "claude-opus-4-6", share: 0.78 }],
    },
  ],
};

describe("LimitEfficiency", () => {
  test("renders summary, all-projects label, unpriced dash, collapsible history and external warning", async () => {
    render(LimitEfficiency, { data: sampleData });

    expect(screen.getByText(/все проекты|all projects/i)).toBeTruthy();
    expect(screen.getAllByText("Claude").length).toBeGreaterThanOrEqual(1);
    expect(screen.getByText("Codex")).toBeTruthy();
    expect(screen.getByText("$1.84")).toBeTruthy();
    expect(screen.getAllByText("—").length).toBeGreaterThan(0);

    const toggle = screen.getByText(/История окон \(1\)|Window history \(1\)/i);
    await fireEvent.click(toggle);
    expect(screen.getByText("⚠")).toBeTruthy();
  });

  test("renders loading, error, and empty states", () => {
    const { unmount } = render(LimitEfficiency, { data: null, loading: true });
    expect(screen.getByText(/Загружаю|Loading/i)).toBeTruthy();
    unmount();

    const err = render(LimitEfficiency, { data: null, error: "Network failed" });
    expect(screen.getByText("Network failed")).toBeTruthy();
    err.unmount();

    render(LimitEfficiency, { data: { min_percent: 5, summary: [], windows: [] } });
    expect(screen.getByText(/недостаточно данных|Not enough data/i)).toBeTruthy();
  });
});

describe("ProviderCards efficiency caption", () => {
  test("shows compact per-1% caption for live windows and omits it for idle windows", () => {
    const subscriptions: Subscription[] = [
      {
        key: "claude",
        computers: [],
        from: null,
        warnAt: 90,
        provider: {
          id: "claude",
          name: "Claude",
          plan: "Max",
          status: "ok",
          state: "ok",
          windows: [
            { id: "five_hour", state: "ok", used_percent: 38, resets_at: "2027-01-15T14:00:00+00:00", window_seconds: 18000, started_at: "2027-01-15T09:00:00+00:00", elapsed: 0.5, target_percent: 50, runs_out_at: null },
            { id: "week", state: "idle", used_percent: 0, resets_at: null, window_seconds: 604800, started_at: null, elapsed: null, target_percent: null, runs_out_at: null },
          ],
        },
      },
      {
        key: "codex",
        computers: [],
        from: null,
        warnAt: 90,
        provider: {
          id: "codex",
          name: "Codex",
          plan: "Pro",
          status: "ok",
          state: "ok",
          windows: [
            { id: "week", state: "ok", used_percent: 22, resets_at: "2027-01-20T14:00:00+00:00", window_seconds: 604800, started_at: "2027-01-13T14:00:00+00:00", elapsed: 0.4, target_percent: 40, runs_out_at: null },
          ],
        },
      },
    ];

    render(ProviderCards, {
      subscriptions,
      efficiency: {
        "claude:five_hour": { costPerPercent: 1.84, tokensNoCachePerPercent: 112_000 },
        "claude:week": { costPerPercent: 14.2, tokensNoCachePerPercent: 890_000 },
        "codex:week": { costPerPercent: null, tokensNoCachePerPercent: 150_000 },
      },
    });

    expect(screen.getByText("~$1.84 · 112k / 1%")).toBeTruthy();
    expect(screen.getByText("150k / 1%")).toBeTruthy();
    expect(screen.queryByText(/890k/)).toBeNull();
  });
});
