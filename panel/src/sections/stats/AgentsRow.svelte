<script lang="ts">
  import { finite } from "../../lib/format.ts";
  import { T } from "../../lib/lang.svelte.ts";
  import Chart from "./Chart.svelte";
  import { duration, type DayActivity, type Role, type Series } from "./stats.ts";

  /** How the agents worked by day: compactions of the context, their working time, how often a task went to the user. */
  let { days, activity, roles }: { days: string[]; activity: DayActivity[]; roles: (Series & { key: Role })[] } = $props();

  const calls = $derived<Series[]>([{ key: "calls", name: T("Обращения", "Calls"), color: "var(--st-warn)" }]);
  const byRole = (values: DayActivity["compactions"]) => roles.map(({ key }) => finite(values?.[key]));
</script>

<h2>{T("Работа агентов", "How the agents worked")}</h2>
<div class="row">
  <Chart title={T("Сжатия контекста по дням", "Context compactions by day")} series={roles} {days} values={activity.map((day) => byRole(day.compactions))} stacked
    axis={{ unit: T("раз", "times"), tick: String, whole: true }} format={(value) => String(value ?? 0)} short={String} />
  <Chart title={T("Время работы агентов", "Working time of the agents")} note={T("без ожидания ваших ответов", "without waiting for your answers")} series={roles} {days}
    values={activity.map((day) => byRole(day.work_minutes).map((minutes) => minutes / 60))} stacked
    axis={{ unit: T("часов", "hours"), tick: String }} format={(value) => duration((value ?? 0) * 60)} short={(value) => String(Number(value.toFixed(1)))} />
  <Chart title={T("Обращения к вам", "Calls to you")} note={T("без одобрения планов", "without plan approvals")} series={calls} {days} values={activity.map((day) => [finite(day.human_calls)])}
    axis={{ unit: T("раз", "times"), tick: String, whole: true }} format={(value) => String(value ?? 0)} short={String} />
</div>

<style>
  h2 { margin: 4px 0 -4px; font-size: 15px; font-weight: 650; }
  .row { display: grid; gap: 12px; grid-template-columns: repeat(3, minmax(0, 1fr)); }
  @media (max-width: 1100px) { .row { grid-template-columns: minmax(0, 1fr); } }
</style>
