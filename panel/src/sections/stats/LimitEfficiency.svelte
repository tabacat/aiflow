<script lang="ts" module>
  export interface LimitModelShare {
    model: string;
    share: number;
  }

  export interface LimitWindowSample {
    provider: string;
    provider_name: string;
    plan?: string | null;
    window: string;
    started_at: string;
    resets_at: string;
    current: boolean;
    used_percent: number;
    tokens_no_cache: number;
    tokens_all: number;
    cost: number | null;
    cost_per_percent: number | null;
    tokens_no_cache_per_percent: number | null;
    tokens_all_per_percent: number | null;
    unexplained_percent: number;
    models: LimitModelShare[];
  }

  export interface LimitWindowSummary {
    provider: string;
    provider_name: string;
    plan?: string | null;
    window: string;
    windows_count: number;
    median_cost_per_percent: number | null;
    median_tokens_no_cache_per_percent: number | null;
    median_tokens_all_per_percent: number | null;
    current_used_percent: number | null;
    current_cost_per_percent: number | null;
    current_tokens_no_cache_per_percent: number | null;
    models: LimitModelShare[];
  }

  export interface LimitEfficiencyData {
    min_percent: number;
    summary: LimitWindowSummary[];
    windows: LimitWindowSample[];
  }
</script>

<script lang="ts">
  import DataTable, { type Column } from "../../kit/DataTable.svelte";
  import { modelName, money, time, tokens } from "../../lib/format.ts";
  import { T } from "../../lib/lang.svelte.ts";

  interface Props {
    data: LimitEfficiencyData | null;
    loading?: boolean;
    error?: string | null;
  }
  let { data, loading = false, error = null }: Props = $props();

  const windowLabel = (id: string) =>
    id === "five_hour" ? T("5 ч", "5h") : id === "week" ? T("неделя", "week") : id === "month" ? T("месяц", "month") : id === "day" ? T("сутки", "day") : id;

  const formatModels = (models: LimitModelShare[]) =>
    models.length ? models.slice(0, 3).map((m) => `${modelName(m.model)} ${Math.round(m.share * 100)}%`).join(" · ") : "—";

  const formatPercent = (value: number | null) => (value == null ? "—" : `${value.toFixed(value % 1 === 0 ? 0 : 1)}%`);

  const summaryColumns = $derived<Column[]>([
    { label: T("Подписка · окно", "Subscription · window") },
    { label: T("Окон", "Windows"), title: T("Число окон с расходом выше порога", "Number of windows above the minimum threshold") },
    { label: T("$ API / 1%", "$ API / 1%"), title: T("Медианная стоимость по API-ценам на 1% лимита", "Median API-equivalent cost per 1% of the limit") },
    { label: T("Токены / 1%", "Tokens / 1%"), title: T("Медиана токенов без cache_read (input + output + cache_write) на 1%", "Median tokens excluding cache_read (input + output + cache_write) per 1%") },
    { label: T("Все токены / 1%", "All tokens / 1%"), title: T("Медиана всех токенов, включая cache_read, на 1%", "Median of all tokens including cache_read per 1%") },
    { label: T("Модели", "Models"), title: T("Доли моделей в учтённых окнах", "Model shares across sampled windows") },
    { label: T("Текущее окно", "Current window"), title: T("Текущий расход окна и оценка цены 1%", "Current window usage and live 1% estimate") },
  ]);

  const historyColumns = $derived<Column[]>([
    { label: T("Окно", "Window") },
    { label: T("Подписка", "Subscription") },
    { label: T("Расход", "Used") },
    { label: T("$ API / 1%", "$ API / 1%") },
    { label: T("Токены / 1%", "Tokens / 1%") },
    { label: T("Все / 1%", "All / 1%") },
    { label: T("Модели", "Models") },
  ]);
</script>

<section aria-labelledby="limit-efficiency">
  <h2 id="limit-efficiency">
    {T("Расход на 1% лимита", "Cost of 1% limit")}
    <span>{T("· по окнам подписок · все проекты", "· by subscription windows · all projects")}</span>
  </h2>

  {#if loading && !data}
    <p class="state">{T("Загружаю статистику лимитов…", "Loading limit efficiency…")}</p>
  {:else if error}
    <p class="state bad">{error}</p>
  {:else if !data || data.summary.length === 0}
    <p class="state">
      {T(
        `Пока недостаточно данных. Снимки лимитов накапливаются каждые 5 минут; в расчёт попадают окна с расходом от ${data?.min_percent ?? 5}%.`,
        `Not enough data yet. Limit snapshots accumulate every 5 minutes; windows with at least ${data?.min_percent ?? 5}% usage are included.`,
      )}
    </p>
  {:else}
    <DataTable columns={summaryColumns} card cell="8px 12px" dim={loading}>
      {#each data.summary as row (`${row.provider}:${row.window}`)}
        <tr>
          <td class="name">
            <span>{row.provider_name || row.provider}</span>
            <span class="win">{windowLabel(row.window)}</span>
            {#if row.plan}<span class="plan">{row.plan}</span>{/if}
          </td>
          <td>{row.windows_count}</td>
          <td class="strong">{row.median_cost_per_percent == null ? "—" : money(row.median_cost_per_percent)}</td>
          <td>{row.median_tokens_no_cache_per_percent == null ? "—" : tokens(Math.round(row.median_tokens_no_cache_per_percent))}</td>
          <td class="muted">{row.median_tokens_all_per_percent == null ? "—" : tokens(Math.round(row.median_tokens_all_per_percent))}</td>
          <td class="models">{formatModels(row.models)}</td>
          <td>
            {#if row.current_used_percent != null}
              <span>{formatPercent(row.current_used_percent)}</span>
              {#if row.current_cost_per_percent != null}
                <span class="muted"> · {money(row.current_cost_per_percent)}</span>
              {:else if row.current_tokens_no_cache_per_percent != null}
                <span class="muted"> · {tokens(Math.round(row.current_tokens_no_cache_per_percent))}</span>
              {/if}
            {:else}
              <span class="muted">—</span>
            {/if}
          </td>
        </tr>
      {/each}
    </DataTable>

    {#if data.windows.length > 0}
      <details>
        <summary>{T(`История окон (${data.windows.length})`, `Window history (${data.windows.length})`)}</summary>
        <DataTable columns={historyColumns} left={2} card cell="7px 12px" dim={loading}>
          {#each data.windows as w (`${w.provider}:${w.window}:${w.resets_at}:${w.started_at}`)}
            <tr>
              <td>
                <span class="period">{time(w.started_at)} – {time(w.resets_at)}</span>
                {#if w.current}<span class="badge">{T("текущее", "current")}</span>{/if}
              </td>
              <td class="name">
                <span>{w.provider_name || w.provider}</span>
                <span class="win">{windowLabel(w.window)}</span>
              </td>
              <td>
                <span>{formatPercent(w.used_percent)}</span>
                {#if w.unexplained_percent >= 2}
                  <span
                    class="ext"
                    title={T(
                      `~${w.unexplained_percent.toFixed(1)}% выросли без активности takt (возможно, расход вне takt)`,
                      `~${w.unexplained_percent.toFixed(1)}% grew without takt activity (possible external usage)`,
                    )}
                  >
                    ⚠
                  </span>
                {/if}
              </td>
              <td class="strong">{w.cost_per_percent == null ? "—" : money(w.cost_per_percent)}</td>
              <td>{w.tokens_no_cache_per_percent == null ? "—" : tokens(Math.round(w.tokens_no_cache_per_percent))}</td>
              <td class="muted">{w.tokens_all_per_percent == null ? "—" : tokens(Math.round(w.tokens_all_per_percent))}</td>
              <td class="models">{formatModels(w.models)}</td>
            </tr>
          {/each}
        </DataTable>
      </details>
    {/if}

    <p class="note">
      {T(
        "Учитываются только токены сессий внутри takt. Если параллельно пользоваться той же подпиской вне takt (веб-чат, другой терминал или компьютер), оценка токенов и $ на 1% будет ниже реальной.",
        "Only tokens from sessions inside takt are counted. Parallel use of the same subscription outside takt (web chat, another terminal, or another machine) lowers the tokens and $ per 1% estimate.",
      )}
    </p>
  {/if}
</section>

<style>
  section { display: flex; flex-direction: column; gap: 10px; }
  h2 { margin: 0; font-size: 15px; font-weight: 650; }
  h2 span { font-weight: 500; font-size: 13px; color: var(--faint); }
  .state { margin: 0; padding: 14px 16px; background: var(--surface); border-radius: 12px; font-size: 13.5px; color: var(--muted); }
  .state.bad { color: var(--w-fail); }
  .name { font-weight: 650; }
  .win { margin-left: 6px; font-weight: 500; font-size: 12.5px; color: var(--muted); }
  .plan { margin-left: 6px; font-weight: 450; font-size: 12px; color: var(--faint); }
  .strong { font-weight: 600; }
  .muted { color: var(--faint); }
  .models { color: var(--muted); font-size: 12.5px; }
  .period { color: var(--muted); font-size: 12.5px; }
  .badge { margin-left: 6px; padding: 1px 6px; border-radius: 999px; font-size: 11px; font-weight: 600; background: var(--lim-track); color: var(--ink); }
  .ext { margin-left: 4px; color: var(--w-wait); cursor: help; }
  details { display: flex; flex-direction: column; gap: 8px; }
  summary { cursor: pointer; font-size: 13px; font-weight: 550; color: var(--muted); user-select: none; }
  summary:hover { color: var(--ink); }
  .note { margin: 0; font-size: 12.5px; line-height: 1.45; color: var(--faint); }
</style>
