<script lang="ts">
  import Button from "../../../kit/Button.svelte";
  import { T } from "../../../lib/lang.svelte.ts";
  import { getPanel } from "../../../lib/panel.svelte.ts";
  import type { Project, Task } from "../../../lib/types.ts";
  import { allowLimit, holdsOf, holdTip, type ShownHold } from "../../limits/index.ts";
  import GoalButtons from "../goal/GoalButtons.svelte";
  import Markdown from "../Markdown.svelte";
  import { chatStrip } from "../model/chatStrip.ts";
  import { goalCard } from "../model/goals.ts";
  import { sessionErrorLine } from "../model/look.ts";
  import { boardOf } from "../state.svelte.ts";
  import { clipping } from "./clip.ts";
  import PrChip from "./PrChip.svelte";
  import WaitButtons from "./WaitButtons.svelte";

  /** In the chat of a task, above the message field: what the task waits for, what to do, and the buttons. `sid`: the session of the chat. */
  let { project, task, sid }: { project: Project; task: Task; sid: string | null } = $props();
  const panel = getPanel();
  const { actions, store } = panel;
  const board = boardOf(panel);

  const current = $derived(!!sid && sid === task.session?.id);
  const strip = $derived(chatStrip(task, board.accessOf(project), { current, holds: holdsOf(store.state), node: project.node?.id }));
  const main = $derived(strip?.actions.filter((one) => one !== "open") ?? []);
  const busy = $derived(actions.isBusy(project.key, task.id));
  const text = $derived(strip?.goal ? goalCard(project, strip.goal).note : (task.needs ?? ""));

  let expanded = $state(false);
  let clipped = $state(false);
  const measure = clipping(() => expanded, (cut) => (clipped = cut));

  let allowing = $state(false);
  let failed = $state("");
  async function allow(hold: ShownHold): Promise<void> {
    if (allowing) return;
    allowing = true;
    failed = "";
    failed = (await allowLimit(panel, hold)) ?? "";
    allowing = false;
  }
</script>

{#if strip}
  <section aria-label={T("Что нужно от вас", "What is needed from you")}>
    <div class={["box", { expanded, clipped }]}>
      <div {@attach measure}>
        {#if task.needs && task.session_error}<div>{sessionErrorLine(task)}</div>{/if}
        {#if text}<Markdown {text} />{/if}
        {#if task.hold}<div>{T("Задача на паузе.", "The task is paused.")}</div>{/if}
        {#if strip.questions.length}
          <ol>{#each strip.questions as question, index (index)}<li><Markdown text={question} /></li>{/each}</ol>
          <div>
            {current ? T("Ответьте в этом чате или напишите «реши сам».", "Answer in this chat, or write “decide yourself”.")
              : T("Ответьте в чате планировщика или напишите там «реши сам».", "Answer in the planner chat, or write “decide yourself” there.")}
          </div>
        {/if}
        {#if task.action}<div><b>{T("Что сделать:", "What to do:")}</b><Markdown text={task.action} /></div>{/if}
        {#if strip.limit}
          <div>{T(`Разрешение действует на все задачи на подписке ${strip.limit.name}.`, `The permission applies to all tasks on the ${strip.limit.name} subscription.`)}</div>
        {/if}
      </div>
    </div>
    {#if clipped || expanded}
      <Button variant="quiet" size="s" class="more" aria-expanded={expanded} onclick={() => (expanded = !expanded)}>
        {expanded ? T("Свернуть", "Collapse") : T("Показать полностью", "Show in full")}
      </Button>
    {/if}
    {#if busy}<div class="accepted">{T("Принято, ждёт прохода очереди…", "Accepted, waiting for the queue pass…")}</div>{/if}
    {#if failed}<div class="error" role="alert">{failed}</div>{/if}
    <div class="actions">
      {#if strip.goal}<GoalButtons {project} goal={strip.goal} answer={!current} />{/if}
      <WaitButtons {project} {task} show={main} />
      {#if strip.resume}
        <Button size="s" variant={main.some((one) => one !== "paths") ? "secondary" : "primary"} disabled={busy} onclick={() => actions.act({ action: "unhold", project: project.key, id: task.id })}>
          {T("Снять с паузы", "Resume")}
        </Button>
      {/if}
      {#if strip.limit}
        <Button size="s" variant="primary" disabled={busy || allowing || !!strip.limit.blocked} title={holdTip(strip.limit)} onclick={() => allow(strip!.limit!)}>
          {allowing ? T("Разрешаю…", "Allowing…") : T("Разрешить работу", "Allow the work")}
        </Button>
      {/if}
      {#if strip.pr}<PrChip {task} />{/if}
      {#if main.length < strip.actions.length}<WaitButtons {project} {task} show={["open"]} />{/if}
    </div>
  </section>
{/if}

<style>
  section {
    flex: none; display: flex; flex-direction: column; align-items: flex-start; gap: 6px; margin: 0 14px 6px; padding: 8px 14px 10px; border-radius: 12px;
    background: var(--wait-soft); color: var(--wait-text); font-size: 12.5px; line-height: 1.45; min-width: 0; overflow-wrap: anywhere;
  }
  .box { align-self: stretch; max-height: 6.8em; overflow: hidden; }
  .clipped:not(.expanded) { -webkit-mask-image: linear-gradient(#000 65%, transparent); mask-image: linear-gradient(#000 65%, transparent); }
  /* A very long text scrolls here: the feed and the buttons stay in view. */
  .expanded { max-height: 40vh; overflow-y: auto; }
  section :global(.more) { padding: 1px 6px; min-height: 0; font-size: 12px; }
  .accepted { color: var(--muted); }
  .error { color: var(--w-fail); }
  .actions { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  b { font-weight: 600; }
  ol { margin: 4px 0 2px; padding-left: 20px; }
  li { margin: 2px 0; }
  :global([data-phone]) section { margin-inline: 8px; }
  :global([data-phone]) section :global(.more) { min-height: var(--tap); }
</style>
