<script lang="ts" module>
  import type { ShownProvider } from "./limits.ts";

  /** One subscription: its windows, and on the server the computers that use it. */
  export interface Subscription {
    key: string;
    provider: ShownProvider;
    /** From this percent the number has the colour of a warning. */
    warnAt: number;
    /** Empty: the page does not name them (the local panel, or only one computer). */
    computers: string[];
    /** All these computers are offline: the time of the data. */
    from?: string | null;
  }
</script>

<script lang="ts">
  import { fullTime } from "../../lib/format.ts";
  import { T } from "../../lib/lang.svelte.ts";
  import { hasData, isLive, percent, tone, windowLabel, windowTip } from "./limits.ts";

  /** The percents of all windows, a line for each subscription. */
  let { subscriptions, ondetails }: { subscriptions: Subscription[]; ondetails: () => void } = $props();
</script>

<section aria-labelledby="limits-title">
  <div class="head">
    <h2 id="limits-title">{T("Лимиты", "Limits")}</h2>
    <button type="button" onclick={ondetails}
      title={T("Расход токенов и лимиты подробно: шкалы, цель на сейчас, прогноз", "Token usage and limits in detail: bars, target for now, forecast")}>{T("Подробно ›", "Details ›")}</button>
  </div>
  {#each subscriptions as { key, provider, warnAt, computers, from } (key)}
    {const name = $derived(provider.name || provider.id)}
    <div class="subscription">
      <div class="row">
        <span class="name" title={name}>{name}</span>
        <span class="windows">
          {#if hasData(provider)}
            {#each provider.windows as window (window.id)}
              <span title={windowTip(window)}><i>{windowLabel(window.id, true)}</i> <b class={tone(window, warnAt)}>{isLive(window) ? percent(window.used_percent) : "—"}</b></span>
            {/each}
          {:else}
            <i title={provider.note}>{T("нет данных", "no data")}</i>
          {/if}
        </span>
      </div>
      {#if computers.length}<div class="about" title={computers.join(", ")}>{computers.join(", ")}</div>{/if}
      {#if from}<div class="about">{T("офлайн, данные от ", "offline, data from ")}{fullTime(from)}</div>{/if}
    </div>
  {/each}
</section>

<style>
  section { flex: none; display: flex; flex-direction: column; gap: 5px; padding: 9px 12px 11px; border-top: 1px solid var(--rule); }
  .head, .row { display: flex; align-items: baseline; gap: 8px; min-width: 0; font-size: 12px; }
  h2 { font-size: 12px; font-weight: 600; color: var(--muted); margin: 0; flex: 1; }
  button { font: inherit; font-size: 12px; border: 0; background: none; padding: 0; color: var(--link); cursor: pointer; }
  button:hover { text-decoration: underline; }
  .subscription { min-width: 0; }
  .name { font-size: 12.5px; font-weight: 600; flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .windows { display: flex; gap: 8px; flex: none; font-variant-numeric: tabular-nums; }
  .about { font-size: 12px; line-height: 1.4; color: var(--muted); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  i { font-style: normal; color: var(--faint); }
  b { font-weight: 600; }
  .pace { color: var(--w-wait); }
  .out { color: var(--w-fail); }
  .none { color: var(--faint); }
</style>
