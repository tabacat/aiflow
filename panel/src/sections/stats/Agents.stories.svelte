<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { T } from "../../lib/lang.svelte.ts";
  import AgentsRow from "./AgentsRow.svelte";
  import type { DayActivity, Role, Series } from "./stats.ts";
  import Tiles, { type Tile } from "./Tiles.svelte";

  // The tiles and the charts of the agents' work, with example numbers.
  const { Story } = defineMeta({ title: "Sections/Statistics of agent work" });

  const ROLES = (): (Series & { key: Role })[] => [
    { key: "planner", name: T("Планировщик", "Planner"), color: "var(--role-planner)" },
    { key: "designer", name: T("Дизайнер", "Designer"), color: "var(--role-designer)" },
    { key: "worker", name: T("Исполнитель", "Worker"), color: "var(--role-worker)" },
    { key: "agent", name: T("Агент плагина", "Plugin agent"), color: "var(--role-agent)" },
    { key: "reviewer", name: T("Ревьюер", "Reviewer"), color: "var(--role-reviewer)" },
    { key: "coordinator", name: T("Координатор", "Coordinator"), color: "var(--role-coordinator)" },
  ];
  const daysOf = (count: number) => Array.from({ length: count }, (_, index) => new Date(Date.UTC(2026, 11, 21 - count + index)).toISOString().slice(0, 10));
  const activityOf = (count: number): DayActivity[] =>
    daysOf(count).map((_, day) => {
      const wave = (day * 7 + 3) % 5;
      return {
        compactions: { planner: wave % 3, designer: day % 4 === 0 ? 1 : 0, worker: 2 + wave, agent: day % 6 === 0 ? 1 : 0, reviewer: day % 3 === 0 ? 1 : 0, coordinator: day % 5 === 0 ? 1 : 0 },
        work_minutes: { planner: 55 + wave * 12, designer: day % 4 === 0 ? 35 : 0, worker: 190 + wave * 45, agent: day % 2 ? 25 + wave * 8 : 0, reviewer: 40 + wave * 9, coordinator: 15 + wave * 3 },
        human_calls: wave,
      };
    });
  const NOTHING = (count: number): DayActivity[] => daysOf(count).map(() => ({}));

  const tiles = (): Tile[] => [
    { label: T("Цена за 7 дн.", "Cost over 7 days"), value: "$61.40", text: T("в среднем $8.77 в рабочий день", "$8.77 per working day on average") },
    { label: T("Всего токенов", "All tokens"), value: "118.6M", text: T("вместе с чтением из кэша", "with cache reads") },
    { label: T("Без чтения кэша", "Without cache reads"), value: "4.8M", text: T("вход + выход + запись в кэш", "input + output + cache write") },
    { label: T("Попадание в кэш", "Cache hit rate"), value: "96%", text: `Claude 97% · ${T("ревьюер", "reviewer")} 88%` },
    { label: T("Сжатия контекста", "Context compactions"), value: "41", text: T("исполнитель 28 · планировщик 7 · ревьюер 3", "worker 28 · planner 7 · reviewer 3") },
    { label: T("Задач поставлено", "Tasks given"), value: "31", text: T("без вопросов и обсуждений", "without questions and discussions") },
    { label: T("Закончено", "Finished"), value: "27", text: T("ни одной не сняли", "none cancelled"), tone: "good" },
    { label: T("Строки", "Lines"), value: "+12.4K / −3.9K", text: T("смержено PR: 25", "merged PRs: 25") },
    { label: T("Агенты работали", "Agents worked"), value: T("43,2 ч", "43.2 h"), text: T("в среднем 6,2 ч в рабочий день", "6.2 h per working day on average") },
    { label: T("Обращения к вам", "Calls to you"), value: "14", text: T("без одобрения планов", "without plan approvals") },
  ];
</script>

{#snippet page(days: string[], activity: DayActivity[])}
  <div style="display: flex; flex-direction: column; gap: 12px; max-width: 1400px; margin: 0 auto; padding: 20px">
    <Tiles tiles={tiles()} />
    <AgentsRow {days} {activity} roles={ROLES()} />
  </div>
{/snippet}

<Story name="Week" asChild>{@render page(daysOf(7), activityOf(7))}</Story>
<Story name="Month" asChild>{@render page(daysOf(30), activityOf(30))}</Story>
<Story name="Three months" asChild>{@render page(daysOf(90), activityOf(90))}</Story>
<!-- An older service sends none of these fields -->
<Story name="Without data" asChild>
  <div style="display: flex; flex-direction: column; gap: 12px; padding: 20px"><AgentsRow days={daysOf(7)} activity={NOTHING(7)} roles={ROLES()} /></div>
</Story>
