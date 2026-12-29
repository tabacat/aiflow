<script lang="ts">
  import { onMount } from "svelte";
  import { back } from "./back.ts";
  import MenuList, { type MenuItem } from "./MenuList.svelte";

  /** A cascading submenu panel anchored to the side of a parent menuitem. */
  interface Props {
    anchor: HTMLElement;
    items: MenuItem[];
    label: string;
    onclose: (back: boolean) => void;
    /** Closes only this submenu and returns focus to its parent item. */
    onback: () => void;
    onpoint?: ((item: MenuItem | null) => void) | undefined;
    onpointerenter?: (() => void) | undefined;
    onpointerleave?: (() => void) | undefined;
  }
  let { anchor, items, label, onclose, onback, onpoint, onpointerenter, onpointerleave }: Props = $props();
  const EDGE = 4;
  const OVERLAP = 2;
  const PAD = 6;
  let place: HTMLElement;
  let list: MenuList;
  let at = $state({ left: 0, top: 0 });
  let ready = $state(false);

  export function focus(index: 0 | -1): void {
    list?.focus(index);
  }

  function position(): void {
    if (!anchor || !place) return;
    const rect = anchor.getBoundingClientRect();
    const width = place.offsetWidth;
    const height = place.offsetHeight;
    const right = rect.right - OVERLAP;
    const left = rect.left - width + OVERLAP;
    const fitsRight = right + width + EDGE <= innerWidth;
    const fitsLeft = left >= EDGE;
    const x = fitsRight || (!fitsLeft && innerWidth - rect.right >= rect.left) ? right : left;
    const clamp = (value: number, size: number, limit: number) => Math.max(EDGE, Math.min(value, limit - size - EDGE));
    const nextLeft = clamp(x, width, innerWidth);
    const nextTop = clamp(rect.top - PAD, height, innerHeight);
    if (at.left !== nextLeft || at.top !== nextTop) at = { left: nextLeft, top: nextTop };
    ready = true;
  }

  onMount(() => {
    place.popover = "manual";
    place.showPopover?.();
    position();
    let frame = requestAnimationFrame(function follow() {
      position();
      frame = requestAnimationFrame(follow);
    });
    return () => cancelAnimationFrame(frame);
  });

  function keydown(event: KeyboardEvent): void {
    if (event.key === "ArrowLeft" || event.key === "Escape") {
      event.preventDefault();
      event.stopPropagation();
      onback();
      return;
    }
    if (event.key === "Tab") {
      event.stopPropagation();
      onclose(false);
      return;
    }
    event.stopPropagation();
    list.keydown(event);
  }
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class={["place", { ready }]} bind:this={place} {@attach back(onback)}
  style:left="{at.left}px" style:top="{at.top}px"
  onkeydown={keydown} {onpointerenter} {onpointerleave}>
  <MenuList {items} {label} {onclose} {onpoint} bind:this={list} />
</div>

<style>
  .place {
    position: fixed; z-index: 95; width: 230px; max-width: calc(100vw - 8px); max-height: calc(100vh - 8px);
    overflow: hidden auto; border-radius: 10px; box-shadow: var(--sh-menu); scrollbar-width: thin; visibility: hidden;
  }
  .place.ready { visibility: visible; }
  :global([data-phone]) .place { width: min(260px, calc(100vw - 16px)); }
</style>
