<script lang="ts" module>
  export interface MenuAction {
    label: string;
    meta?: string;
    danger?: boolean;
    disabled?: boolean;
    title?: string;
    run: () => void;
  }
  export interface MenuGroup {
    label: string;
    meta?: string;
    disabled?: boolean;
    title?: string;
    items: MenuItem[];
  }
  export type MenuItem = MenuAction | MenuGroup | "separator";
</script>

<script lang="ts">
  import { onDestroy, tick } from "svelte";
  import Icon from "./Icon.svelte";
  import Submenu from "./Submenu.svelte";

  /** The open list of a menu. Who shows it sets the place, the width and what `onclose` does with the focus. */
  interface Props {
    items: MenuItem[];
    label: string;
    onclose: (back: boolean) => void;
    /** The item under the pointer or the one that the keys have reached; null when there is none any more. */
    onpoint?: ((item: MenuItem | null) => void) | undefined;
  }
  let { items, label, onclose, onpoint }: Props = $props();
  const GRACE = 130;
  let list: HTMLElement;
  /** The pointer has moved over the list. A menu that opens under a pointer at rest is not pointed at. */
  let moved = false;
  let openIndex = $state<number | null>(null);
  let triggers = $state<Record<number, HTMLButtonElement | undefined>>({});
  let submenu = $state<Submenu>();
  let closeTimer: ReturnType<typeof setTimeout> | undefined;
  let subPointed = false;

  const openGroup = $derived.by(() => {
    if (openIndex === null) return null;
    const item = items[openIndex];
    return item && item !== "separator" && "items" in item && !item.disabled ? item : null;
  });

  const enabled = () => [...list.children].filter((el): el is HTMLButtonElement => el.matches("[role=menuitem]:not(:disabled)"));
  const activeEntries = () => items.flatMap((item, index) => (item !== "separator" && !item.disabled ? [{ item, index }] : []));

  function cancelClose(): void {
    clearTimeout(closeTimer);
    closeTimer = undefined;
  }

  function scheduleClose(): void {
    cancelClose();
    closeTimer = setTimeout(() => closeSubmenu(false), GRACE);
  }

  function pointOwn(item: MenuAction | null): void {
    subPointed = false;
    onpoint?.(item);
  }

  function pointSub(item: MenuItem | null): void {
    subPointed = item !== null;
    onpoint?.(item);
  }

  function closeSubmenu(restoreFocus: boolean): void {
    cancelClose();
    const prev = openIndex;
    if (prev === null) return;
    openIndex = null;
    if (subPointed) {
      subPointed = false;
      onpoint?.(null);
    }
    if (restoreFocus) triggers[prev]?.focus();
  }

  async function openSubmenu(index: number, moveFocus: boolean): Promise<void> {
    const target = items[index];
    if (!target || target === "separator" || !("items" in target) || target.disabled) return;
    cancelClose();
    const changed = openIndex !== index;
    openIndex = index;
    if (changed && subPointed) {
      subPointed = false;
      onpoint?.(null);
    }
    if (moveFocus) {
      await tick();
      submenu?.focus(0);
    }
  }

  onDestroy(cancelClose);

  /** Puts the focus on the first item (0) or on the last one (-1). */
  export function focus(at: 0 | -1): void {
    enabled().at(at)?.focus();
  }

  /** The keys of an open menu, also when the focus is still on its button. */
  export function keydown(event: KeyboardEvent): void {
    if (event.key === "Escape") {
      event.preventDefault();
      event.stopPropagation();
      if (openIndex !== null) {
        closeSubmenu(true);
        return;
      }
      onclose(true);
      return;
    }
    const buttons = enabled();
    if (!buttons.length) return;
    const at = buttons.indexOf(document.activeElement as HTMLButtonElement);
    const entries = activeEntries();
    if ((event.key === "ArrowRight" || event.key === "Enter" || event.key === " ") && at >= 0) {
      const entry = entries[at];
      if (entry && "items" in entry.item) {
        event.preventDefault();
        event.stopPropagation();
        void openSubmenu(entry.index, true);
        return;
      }
    }
    const to = { ArrowDown: (at + 1) % buttons.length, ArrowUp: (Math.max(at, 0) - 1 + buttons.length) % buttons.length, Home: 0, End: buttons.length - 1 }[event.key];
    if (to === undefined) return;
    event.preventDefault();
    if (openIndex !== null) closeSubmenu(false);
    buttons[to]!.focus();
    const next = entries[to]!.item;
    // Not with every focus: the first item has it as soon as the menu opens, also by the mouse.
    pointOwn("items" in next ? null : next);
  }
</script>

<div class="menu" role="menu" aria-label={label} bind:this={list}>
  {#each items as item, index (index)}
    {#if item === "separator"}
      <div class="separator" role="separator"></div>
    {:else if "items" in item}
      <button type="button" role="menuitem" class={["item", { active: openIndex === index }]} disabled={item.disabled} title={item.title}
        aria-haspopup="menu" aria-expanded={openIndex === index}
        bind:this={triggers[index]}
        onpointermove={() => { if (item.disabled) return; moved = true; cancelClose(); pointOwn(null); if (openIndex !== index) void openSubmenu(index, false); }}
        onpointerenter={() => { if (!moved || item.disabled) return; cancelClose(); pointOwn(null); if (openIndex !== index) void openSubmenu(index, false); }}
        onpointerleave={() => { if (openIndex === index) scheduleClose(); }}
        onclick={(event) => { if (item.disabled) return; pointOwn(null); void openSubmenu(index, event.detail === 0); }}>
        <span>{item.label}</span>
        <span class="end">{#if item.meta}<span class="meta">{item.meta}</span>{/if}<span class="arrow" aria-hidden="true"><Icon name="chevron" size={12} /></span></span>
      </button>
    {:else}
      <button type="button" role="menuitem" class={["item", item.danger && "danger"]} disabled={item.disabled} title={item.title}
        onpointermove={() => { moved = true; if (openIndex !== null) scheduleClose(); pointOwn(item); }}
        onpointerenter={() => { if (!moved) return; if (openIndex !== null) scheduleClose(); pointOwn(item); }}
        onpointerleave={() => pointOwn(null)}
        onblur={() => pointOwn(null)}
        onclick={() => { const { run } = item; onclose(true); run(); }}>
        <span>{item.label}</span>{#if item.meta}<span class="meta">{item.meta}</span>{/if}
      </button>
    {/if}
  {/each}
  {#if openGroup && openIndex !== null && triggers[openIndex]}
    {#key openIndex}
      <Submenu anchor={triggers[openIndex]!} items={openGroup.items} label={openGroup.label}
        {onclose} onback={() => closeSubmenu(true)} onpoint={pointSub}
        onpointerenter={cancelClose} onpointerleave={scheduleClose} bind:this={submenu} />
    {/key}
  {/if}
</div>

<style>
  .menu {
    display: flex; flex-direction: column; background: var(--surface); border-radius: 10px; padding: 6px; box-shadow: var(--sh-menu); font-size: 13.5px;
  }
  .item {
    font: inherit; cursor: pointer; display: inline-flex; align-items: center; justify-content: space-between; gap: 8px; background: none; border: 0;
    border-radius: 6px; padding: 8px 10px; min-height: 36px; font-size: 13.5px; font-weight: 400; color: var(--ink); text-align: left; line-height: 1.3;
  }
  .end { flex: none; display: inline-flex; align-items: center; gap: 6px; }
  .arrow { flex: none; display: inline-flex; color: var(--faint); }
  .meta { font-size: 12px; color: var(--faint); }
  .item:hover:not(:disabled), .item.active { background: var(--surface-2); }
  .item:focus-visible { outline: none; background: var(--menu-focus); box-shadow: var(--ring-item); }
  .danger { color: var(--w-fail); }
  .item:disabled { opacity: .45; cursor: not-allowed; }
  .separator { height: 1px; background: var(--line); margin: 4px 0; }
  :global([data-phone]) .item { min-height: var(--tap); font-size: 14.5px; }
</style>
