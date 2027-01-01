<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import LimitEfficiency, { type LimitEfficiencyData } from "./LimitEfficiency.svelte";

  const now = Date.now();
  const hoursAgo = (h: number) => new Date(now - h * 3600_000).toISOString();

  const sample: LimitEfficiencyData = {
    min_percent: 5,
    summary: [
      {
        provider: "claude",
        provider_name: "Claude",
        plan: "Max 20x",
        window: "five_hour",
        windows_count: 6,
        median_cost_per_percent: 1.84,
        median_tokens_no_cache_per_percent: 112_000,
        median_tokens_all_per_percent: 1_950_000,
        current_used_percent: 38,
        current_cost_per_percent: 1.91,
        current_tokens_no_cache_per_percent: 118_000,
        models: [
          { model: "claude-opus-4-6", share: 0.72 },
          { model: "claude-sonnet-4-6", share: 0.28 },
        ],
      },
      {
        provider: "claude",
        provider_name: "Claude",
        plan: "Max 20x",
        window: "week",
        windows_count: 3,
        median_cost_per_percent: 14.2,
        median_tokens_no_cache_per_percent: 890_000,
        median_tokens_all_per_percent: 16_400_000,
        current_used_percent: 61.5,
        current_cost_per_percent: 13.8,
        current_tokens_no_cache_per_percent: 860_000,
        models: [
          { model: "claude-opus-4-6", share: 0.65 },
          { model: "claude-sonnet-4-6", share: 0.31 },
          { model: "claude-haiku-4-5", share: 0.04 },
        ],
      },
      {
        provider: "codex",
        provider_name: "Codex",
        plan: "Pro",
        window: "five_hour",
        windows_count: 4,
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
        plan: "Max 20x",
        window: "five_hour",
        started_at: hoursAgo(3),
        resets_at: hoursAgo(-2),
        current: true,
        used_percent: 38,
        tokens_no_cache: 4_484_000,
        tokens_all: 76_100_000,
        cost: 72.58,
        cost_per_percent: 1.91,
        tokens_no_cache_per_percent: 118_000,
        tokens_all_per_percent: 2_002_632,
        unexplained_percent: 0,
        models: [
          { model: "claude-opus-4-6", share: 0.78 },
          { model: "claude-sonnet-4-6", share: 0.22 },
        ],
      },
      {
        provider: "claude",
        provider_name: "Claude",
        plan: "Max 20x",
        window: "five_hour",
        started_at: hoursAgo(10),
        resets_at: hoursAgo(5),
        current: false,
        used_percent: 64,
        tokens_no_cache: 6_912_000,
        tokens_all: 121_600_000,
        cost: 113.92,
        cost_per_percent: 1.78,
        tokens_no_cache_per_percent: 108_000,
        tokens_all_per_percent: 1_900_000,
        unexplained_percent: 6.5,
        models: [
          { model: "claude-opus-4-6", share: 0.68 },
          { model: "claude-sonnet-4-6", share: 0.32 },
        ],
      },
      {
        provider: "claude",
        provider_name: "Claude",
        plan: "Max 20x",
        window: "week",
        started_at: hoursAgo(120),
        resets_at: hoursAgo(-48),
        current: true,
        used_percent: 61.5,
        tokens_no_cache: 52_890_000,
        tokens_all: 998_000_000,
        cost: 848.7,
        cost_per_percent: 13.8,
        tokens_no_cache_per_percent: 860_000,
        tokens_all_per_percent: 16_227_642,
        unexplained_percent: 0,
        models: [
          { model: "claude-opus-4-6", share: 0.65 },
          { model: "claude-sonnet-4-6", share: 0.35 },
        ],
      },
    ],
  };

  const { Story } = defineMeta({ title: "Sections/Stats/LimitEfficiency", component: LimitEfficiency });
</script>

<Story name="With data" args={{ data: sample }} />
<Story name="Empty" args={{ data: { min_percent: 5, summary: [], windows: [] } }} />
<Story name="Loading" args={{ data: null, loading: true }} />
<Story name="Error" args={{ data: null, error: "Failed to load limit efficiency statistics" }} />
