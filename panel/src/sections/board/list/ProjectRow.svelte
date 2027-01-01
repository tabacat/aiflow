<script lang="ts">
  import Button from "../../../kit/Button.svelte";
  import Icon from "../../../kit/Icon.svelte";
  import { T } from "../../../lib/lang.svelte.ts";
  import { getPanel } from "../../../lib/panel.svelte.ts";
  import { projectName } from "../../../lib/tasks.ts";
  import type { Project } from "../../../lib/types.ts";
  import { openProjectSettings } from "../../project-settings/index.ts";
  import { cdChip, rowChip } from "../model/ci.ts";
  import { countTasks, depsOf, liveTasks, projectSummary } from "../model/live.ts";
  import { repoLink } from "../model/queue.ts";
  import { boardOf } from "../state.svelte.ts";
  import ListRow from "./ListRow.svelte";
  import OwnerLink from "./OwnerLink.svelte";

  interface Props {
    project: Project;
    place: "" | "inside" | "last";
    /** Null: the panel has no groups. */
    ondrag: ((event: DragEvent) => void) | null;
    dragged: boolean;
    drop: { text: string; tip: string } | null;
    /** Inline rename is active for this project row. */
    renaming?: boolean | undefined;
    onrename?: (() => void) | undefined;
    onrenamed?: ((value: string | null) => void) | undefined;
    /** After the board shows the project, and before a window of it opens. */
    onpick?: (() => void) | undefined;
  }
  let { project, place, ondrag, dragged, drop, renaming = false, onrename, onrenamed, onpick }: Props = $props();
  const panel = getPanel();
  const { store, ui } = panel;
  const board = boardOf(panel);

  const prefix = $derived(project.node ? `${project.node.name || project.node.id} / ` : undefined);
  const name = $derived(projectName(project));
  const counts = $derived(countTasks(liveTasks(depsOf(store.state), project)));
  const repo = $derived(repoLink(project));

  function pick(): void {
    ui.select({ project: project.key });
    panel.desktop?.projectOpened?.(project.key);
    onpick?.();
  }
  function open(window: () => void): void {
    onpick?.();
    window();
  }
</script>

{#snippet handle()}
  <span class="grip" draggable="true" aria-hidden="true" ondragstart={ondrag} title={T("Перетащите на другой проект, чтобы объединить в группу", "Drag onto another project to group them")}>
    <svg viewBox="0 0 8 14"><g fill="currentColor">{#each [2.5, 7, 11.5] as y (y)}<circle cx="2" cy={y} r="1.2" /><circle cx="6" cy={y} r="1.2" />{/each}</g></svg>
  </span>
{/snippet}

{#snippet owner()}{#if repo}<OwnerLink {repo} />{/if}{/snippet}

{#snippet buttons()}
  <Button variant="icon" title={T("Дать задачу", "Give a task")} aria-label={T(`Дать задачу в ${name}`, `Give a task to ${name}`)} onclick={() => open(() => board.giveTask(project.key))}><Icon name="plus" size={14} /></Button>
  <Button variant="icon" title={T("Настройки проекта", "Project settings")} aria-label={T(`Настройки проекта ${name}`, `Project settings ${name}`)} onclick={() => open(() => openProjectSettings(panel, project.key))}><Icon name="gear" size={15} /></Button>
{/snippet}

<ListRow {prefix} name={project.name} selected={ui.project === project.key} summary={projectSummary(project, counts)} {counts} {place} {drop} chips={[{ view: rowChip(project), target: { kind: "base", project: project.key } }, { view: cdChip(project) }]}
  class={["project-row", dragged && "dragged"]} data-drop-project={ondrag ? project.key : undefined} onpick={pick}
  canRename={board.canRename(project)} {renaming} {onrename} {onrenamed}
  grip={ondrag ? handle : undefined} lead={repo ? owner : undefined} buttons={project.error ? undefined : buttons} />

<style>
  .grip {
    position: absolute; z-index: 1; top: 10px; left: 4px; width: 14px; height: 20px; display: flex; align-items: center; justify-content: center; cursor: grab;
    color: var(--track);
  }
  svg { width: 8px; height: 14px; }
  :global(.project-row:hover) .grip, :global(.project-row.dragged) .grip { color: var(--muted); }
  :global(.project-row.inside) .grip { left: 10px; }
  :global(.project-row.dragged) { opacity: .45; }
  :global([data-phone]) .grip { top: 20px; }
</style>
