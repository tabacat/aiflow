<script lang="ts">
  import Button from "../../kit/Button.svelte";
  import { T } from "../../lib/lang.svelte.ts";

  /** Only for the stories: what the page of a plugin can look like with the colours of the panel. */
  const ideas = $derived([
    { name: T("Экспорт отчёта в CSV", "Export the report as CSV"), points: 8 },
    { name: T("Тёмная тема писем", "Dark theme of the mails"), points: 5 },
    { name: T("Поиск по архиву", "Search in the archive"), points: 3 },
  ]);
</script>

<main>
  <header><h1>{T("Доска идей", "Idea board")}</h1><Button variant="primary">{T("Добавить идею", "Add an idea")}</Button></header>
  <ul>
    {#each ideas as { name, points } (name)}<li><span>{name}</span><b>{points}</b></li>{/each}
  </ul>
</main>

<style>
  main { min-height: 100vh; padding: 20px 24px; background: var(--bg); color: var(--ink); }
  header { display: flex; align-items: center; justify-content: space-between; gap: 12px; margin-bottom: 16px; }
  h1 { margin: 0; font-size: 18px; font-weight: 700; }
  ul { list-style: none; margin: 0; padding: 0; background: var(--surface); border-radius: 12px; box-shadow: 0 0 0 1px var(--rule); }
  li { display: flex; justify-content: space-between; gap: 12px; padding: 12px 16px; font-size: 14px; }
  li + li { border-top: 1px solid var(--line); }
  b { color: var(--muted); font-variant-numeric: tabular-nums; }
</style>
