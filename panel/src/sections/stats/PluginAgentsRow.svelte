<script lang="ts">
  import { T } from "../../lib/lang.svelte.ts";
  import Chart from "./Chart.svelte";
  import { compact, REST, spendOf, topModels, usd, type ByModel, type ModelSpend, type Series } from "./stats.ts";

  /** Spending by agent of a plugin: what the role "Plugin agent" is made of. Without such spending there is nothing. */
  interface Props {
    days: string[];
    /** For each day: plugin → agent. */
    spend: Record<string, Record<string, ModelSpend>>[];
    /** The name of a plugin; a removed one has only its id. */
    pluginName: (id: string) => string;
  }
  let { days, spend, pluginName }: Props = $props();

  /** One key for a plugin with its agent: then the colours and the rest work as for the models. */
  const byAgent = $derived(spend.map((day): ByModel<ModelSpend> => ({
    agent: Object.fromEntries(Object.entries(day).flatMap(([plugin, agents]) => Object.entries(agents).map(([agent, use]) => [`${plugin}/${agent}`, use]))),
  })));
  const agents = $derived(topModels(byAgent));
  function nameOf(key: string): string {
    if (key === REST) return T("Другие", "Others");
    const [plugin, agent] = key.split("/") as [string, string];
    return `${pluginName(plugin)} · ${agent}`;
  }
  const series = $derived(agents.map((key, at): Series => ({ key, name: nameOf(key), color: key === REST ? "var(--model-rest)" : `var(--model-${at + 1})` })));
  const valuesOf = (key: keyof ModelSpend) => byAgent.map((day) => spendOf(day, ["agent"], agents, key));
</script>

{#if agents.length}
  <h2>{T("По агентам плагинов", "By plugin agent")}</h2>
  <div class="row">
    <Chart title={T("Цена по агентам", "Cost by agent")} {series} {days} values={valuesOf("cost")} stacked axis={{ unit: "$", tick: (value) => "$" + compact(value) }}
      format={(value) => usd(value ?? 0)} short={(value) => "$" + compact(value)} />
    <Chart title={T("Токены по агентам", "Tokens by agent")} note={T("без чтения кэша", "without cache reads")} {series} {days} values={valuesOf("tokens")} stacked
      axis={{ unit: T("токенов", "tokens"), tick: compact }} format={(value) => compact(value ?? 0)} short={compact} />
  </div>
{/if}

<style>
  h2 { margin: 4px 0 -4px; font-size: 15px; font-weight: 650; }
  .row { display: grid; gap: 12px; grid-template-columns: repeat(2, minmax(0, 1fr)); }
  @media (max-width: 1100px) { .row { grid-template-columns: minmax(0, 1fr); } }
</style>
