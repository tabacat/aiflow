<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import PluginAgentsRow from "./PluginAgentsRow.svelte";
  import type { ModelSpend } from "./stats.ts";

  const NAMES: Record<string, string> = { "acme-board": "Acme Board", "release-notes": "Release Notes" };
  const daysOf = (count: number) => Array.from({ length: count }, (_, index) => new Date(Date.UTC(2026, 11, 28 - count + index)).toISOString().slice(0, 10));
  const use = (tokens: number, price: number) => ({ tokens, cost: (tokens / 1e6) * price });
  const spendOf = (count: number, more = 0) => daysOf(count).map((_, day): Record<string, Record<string, ModelSpend>> => {
    const wave = 1 + ((day * 7) % 5) * 0.2;
    return {
      "acme-board": { sorter: use(38_000 * wave, 8), ...(day % 2 && { writer: use(90_000 * wave, 14) }) },
      "release-notes": day % 3 ? {} : { collector: use(55_000 * wave, 8) },
      ...(more && { "old-plugin": Object.fromEntries(Array.from({ length: more }, (_, n) => [`helper-${n + 1}`, use(6_000 * (n + 1), 8)])) }),
    };
  });

  const { Story } = defineMeta({ title: "Sections/Statistics by plugin agent", component: PluginAgentsRow, args: { days: daysOf(7), spend: spendOf(7), pluginName: (id: string) => NAMES[id] ?? id } });
</script>

<Story name="Week" />
<Story name="Month" args={{ days: daysOf(30), spend: spendOf(30) }} />
<Story name="Many agents and a removed plugin" args={{ spend: spendOf(7, 6) }} />
<Story name="Nothing spent" args={{ spend: daysOf(7).map(() => ({})) }} />
