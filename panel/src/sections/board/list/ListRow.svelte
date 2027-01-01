<script lang="ts">
  import type { Snippet } from "svelte";
  import type { Attachment } from "svelte/attachments";
  import type { HTMLAttributes } from "svelte/elements";
  import { T } from "../../../lib/lang.svelte.ts";
  import CheckChip from "../ci/CheckChip.svelte";
  import type { ChipView, CiTarget } from "../model/ci.ts";
  import type { Counts, Summary } from "../model/live.ts";
  import TaskBar from "./TaskBar.svelte";

  /** A row of the left column that selects what the board shows. The other buttons are beside the main one, not in it. */
  interface Props extends HTMLAttributes<HTMLDivElement> {
    name: string;
    /** Optional prefix shown before `name` (e.g. Hub node name); stays visible during inline rename. */
    prefix?: string | undefined;
    selected: boolean;
    summary: Summary;
    counts: Counts;
    /** With `target` a chip opens the window of the checks and does not select the row. */
    chips?: { view: ChipView | null; target?: CiTarget }[];
    /** What a drop here does; it stands in place of the summary. */
    drop?: { text: string; tip: string } | null;
    /** In an open group. */
    place?: "" | "inside" | "last";
    onpick: () => void;
    /** Inline rename is active for this row. */
    renaming?: boolean | undefined;
    /** Clicking the name text of an already-selected row starts inline rename. */
    canRename?: boolean | undefined;
    onrename?: (() => void) | undefined;
    /** Null: cancelled (Escape). */
    onrenamed?: ((value: string | null) => void) | undefined;
    renameLabel?: string | undefined;
    grip?: Snippet;
    /** A mark of 18 px before the name. */
    lead?: Snippet;
    buttons?: Snippet;
  }
  let {
    name,
    prefix,
    selected,
    summary,
    counts,
    chips = [],
    drop,
    place = "",
    onpick,
    renaming = false,
    canRename = false,
    onrename,
    onrenamed,
    renameLabel,
    grip,
    lead,
    buttons,
    class: extra,
    ...rest
  }: Props = $props();
  const line = $derived(drop?.text ? { tone: "drop", text: drop.text } : summary);
  const fullName = $derived(prefix ? prefix + name : name);
  const editable = $derived(selected && canRename && !!onrename);

  let settled = false;
  const select: Attachment<HTMLInputElement> = (input) => {
    settled = false;
    input.focus();
    input.select();
  };

  function finish(value: string | null): void {
    if (settled) return;
    settled = true;
    onrenamed?.(value);
  }

  function clickName(event: MouseEvent): void {
    if (!editable) return;
    event.stopPropagation();
    event.preventDefault();
    onrename?.();
  }

  function keydown(event: KeyboardEvent & { currentTarget: HTMLInputElement }): void {
    if (event.key !== "Enter" && event.key !== "Escape") return;
    event.preventDefault();
    event.stopPropagation();
    finish(event.key === "Enter" ? event.currentTarget.value : null);
  }

  /** The chips lie over the main button: a press on one without a window is a press on the row. */
  function pressed({ target }: MouseEvent): void {
    if (!(target as Element).closest("button")) onpick();
  }
</script>

<div {...rest} class={["row", place && "inside", place === "last" && "last", { selected, drop, grip, led: lead, "has-buttons": !!buttons }, extra]} title={drop?.tip}>
  {@render grip?.()}
  {#if lead}<span class="lead">{@render lead()}</span>{/if}
  <button type="button" class="pick" aria-pressed={selected} onclick={onpick}>
    <b class={{ short: buttons, hidden: renaming }} title={fullName}>{#if prefix}<span class="prefix">{prefix}</span>{/if}<!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions --><span class={["name-text", editable && "editable"]} title={editable ? T(`${fullName} — нажмите, чтобы переименовать`, `${fullName} — click to rename`) : undefined} onclick={editable ? clickName : undefined}>{name}</span></b>
    <span class={["summary", line.tone]} title={line.text}>{line.text}</span>
    <span class="bar"><TaskBar {counts} /></span>
  </button>
  {#if renaming}
    <div class="rename-overlay">
      {#if prefix}<span class="prefix">{prefix}</span>{/if}
      <input
        type="text"
        value={name}
        maxlength="60"
        aria-label={renameLabel ?? T("Название проекта", "Project name")}
        onkeydown={keydown}
        onblur={(event) => finish(event.currentTarget.value)}
        {@attach select}
      />
    </div>
  {/if}
  <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
  <span class="chips" data-ci-beside onclick={pressed}>
    {#each chips as { view, target }, index (index)}{#if view}<CheckChip {view} {target} />{/if}{/each}
  </span>
  {#if buttons}<span class="buttons">{@render buttons()}</span>{/if}
</div>

<style>
  /* The name, the summary with the chips, the bar. The main button takes the whole row; the chips stand over it, in its second line. */
  .row {
    --pick-left: 12px;
    --b-pad-left: 0px;
    --name-left: calc(var(--pick-left) + var(--b-pad-left));
    --name-right: 10px;
    position: relative; display: grid; grid-template: auto auto auto / minmax(0, 1fr) auto; row-gap: 2px; flex: none; border-radius: 8px; color: var(--ink);
  }
  .row:hover { background: var(--surface-2); }
  .pick {
    grid-area: 1 / 1 / 4 / 3; display: grid; grid-template: subgrid / subgrid; width: 100%; padding: 8px 10px 9px var(--pick-left); border: 0;
    border-radius: 8px; background: transparent; color: inherit; font: inherit; line-height: normal; text-align: left; cursor: pointer;
  }
  .pick:focus-visible { outline: none; box-shadow: var(--ring); }
  .chips { grid-area: 2 / 2; align-self: center; display: flex; gap: 6px; padding: 0 10px 0 6px; cursor: pointer; }
  .chips > :global(.ci) { margin-top: 2px; }
  .buttons { position: absolute; z-index: 1; top: 8px; right: 10px; display: flex; gap: 2px; }
  .buttons :global(.btn) { width: 24px; height: 24px; padding: 0; color: var(--faint); }
  .row:hover .buttons :global(.btn), .selected .buttons :global(.btn) { color: var(--ink); }
  .buttons :global(.btn:hover) { background: var(--surface); }
  b, .bar { grid-column: 1 / -1; min-width: 0; }
  b { min-height: 24px; line-height: 24px; font-size: 13.5px; font-weight: 600; padding-left: var(--b-pad-left); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  b.hidden { visibility: hidden; }
  .prefix { white-space: pre; }
  .name-text.editable:hover { cursor: text; }
  .short { padding-right: 52px; }
  .has-buttons { --name-right: 62px; }
  .grip { --b-pad-left: 10px; }
  .lead { position: absolute; z-index: 1; top: 11px; left: 12px; }
  .grip .lead { left: 22px; }
  .inside .lead { left: 18px; }
  .inside.grip .lead { left: 28px; }
  .led { --b-pad-left: 24px; }
  .led.grip { --b-pad-left: 34px; }
  .rename-overlay {
    position: absolute; z-index: 2; top: 8px; left: var(--name-left); right: var(--name-right); height: 24px; display: flex; align-items: center;
  }
  .rename-overlay .prefix { flex: none; font-size: 13.5px; font-weight: 600; line-height: 24px; color: var(--ink); }
  .rename-overlay input {
    flex: 1; min-width: 0; margin: 0 0 0 -5px; padding: 0 4px; height: 24px; line-height: 22px; box-sizing: border-box;
    border: 1px solid var(--link); border-radius: 4px; background: var(--surface); color: var(--ink);
    font: inherit; font-size: 13.5px; font-weight: 600; outline: none;
  }
  .summary { align-self: center; min-width: 0; line-height: 22px; font-size: 12px; color: var(--muted); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .summary.wait { color: var(--w-wait); }
  .summary.fail { color: var(--w-fail); }
  .summary.none { color: var(--ahead); }
  .summary.goal { color: var(--goal-text); }
  .summary.drop { color: var(--link); }
  .inside { --pick-left: 18px; background: var(--grp-bg); border-radius: 0; margin-top: -4px; }
  .last { border-radius: 0 0 10px 10px; margin-bottom: 6px; }
  .last .pick { border-radius: 0 0 10px 10px; }
  .selected, .inside:hover { background: var(--step); }
  .row.drop { background: var(--live-bg); box-shadow: inset 0 0 0 1.5px var(--link); }
  :global([data-phone]) .buttons { top: 4px; right: 4px; gap: 0; }
  :global([data-phone]) b { min-height: 36px; line-height: 36px; font-size: 14.5px; }
  :global([data-phone]) .short { padding-right: calc(2 * var(--tap)); }
  /* The mark is a link with a place for a finger around it. */
  :global([data-phone]) .lead { top: calc(26px - var(--tap) / 2); margin-left: calc(9px - var(--tap) / 2); }
</style>
