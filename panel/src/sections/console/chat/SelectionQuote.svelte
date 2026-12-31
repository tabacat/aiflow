<script lang="ts">
  import { untrack } from "svelte";
  import { back } from "../../../kit/back.ts";
  import { T } from "../../../lib/lang.svelte.ts";

  /** Viewport rectangle of the active text selection inside a chat message. */
  export interface SelectionRect {
    left: number;
    top: number;
    right: number;
    bottom: number;
  }

  /**
   * Floating quote button shown near a text selection in chat messages.
   * Centered above the selection by default; flips below when near the top of the viewport.
   */
  interface Props {
    rect: SelectionRect;
    onquote: () => void;
    onclose: () => void;
  }

  let { rect, onquote, onclose }: Props = $props();

  const EDGE = 8;
  const GAP = 8;
  const QUOTE_ICON = "M3 3.5v9M6.5 4.8h6.5M6.5 8h6.5M6.5 11.2h4.2";

  let place: HTMLElement | undefined = $state();
  let at = $state(untrack(() => ({ left: rect.left, top: rect.top })));

  $effect(() => {
    if (!place) return;
    const width = place.offsetWidth;
    const height = place.offsetHeight;
    const centered = (rect.left + rect.right) / 2 - width / 2;
    const left = Math.max(EDGE, Math.min(centered, innerWidth - width - EDGE));
    const above = rect.top - height - GAP;
    const below = rect.bottom + GAP;
    const rawTop = above >= EDGE ? above : below;
    const top = Math.max(EDGE, Math.min(rawTop, innerHeight - height - EDGE));
    at = { left, top };
  });

  function keydown(event: KeyboardEvent) {
    if (event.key !== "Escape") return;
    event.preventDefault();
    event.stopPropagation();
    onclose();
  }
</script>

<svelte:window onkeydown={keydown} onresize={onclose} />

<div class="pop" role="toolbar" aria-label={T("Действия с выделением", "Selection actions")}
  bind:this={place} {@attach back(onclose)} style:left="{at.left}px" style:top="{at.top}px">
  <button type="button" class="quote"
    onmousedown={(event) => event.preventDefault()}
    onclick={onquote}>
    <svg viewBox="0 0 16 16" width="15" height="15" fill="none" stroke="currentColor" stroke-width="1.5"
      stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d={QUOTE_ICON} /></svg>
    <span>{T("Цитировать", "Quote")}</span>
  </button>
</div>

<style>
  .pop {
    position: fixed; z-index: 80; display: inline-flex; align-items: center; padding: 3px;
    background: var(--surface); border-radius: 9px; box-shadow: var(--sh-menu);
  }
  .quote {
    font: inherit; font-size: 12.5px; font-weight: 500; line-height: 1.2; color: var(--ink);
    display: inline-flex; align-items: center; gap: 6px; padding: 5px 10px; min-height: 28px;
    border: 0; border-radius: 6px; background: transparent; cursor: pointer; white-space: nowrap;
  }
  .quote:hover { background: var(--surface-2); }
  .quote:focus-visible { outline: none; background: var(--menu-focus); box-shadow: var(--ring-item); }
  .quote svg { display: block; flex: none; color: var(--muted); }
  .quote:hover svg, .quote:focus-visible svg { color: var(--ink); }
  :global([data-phone]) .quote { min-height: var(--tap); padding: 6px 14px; font-size: 13.5px; }
</style>
