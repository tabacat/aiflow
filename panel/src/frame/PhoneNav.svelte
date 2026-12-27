<script lang="ts">
  import Count from "../kit/Count.svelte";
  import Icon, { type IconName } from "../kit/Icon.svelte";
  import { T } from "../lib/lang.svelte.ts";

  /** The bar at the bottom of a phone: two pages, the current steps and the sheet with everything else. Its height is in reset.css: what stands over it needs it too. */
  export type PhonePlace = "tasks" | "steps" | "events" | "more";
  interface Props {
    /** Where the user is: "steps" while the drawer is open, "more" on a page that is only in the sheet. */
    place: PhonePlace;
    /** How many steps wait for the user. */
    waiting: number;
    onpick: (place: PhonePlace) => void;
    /** The button that opens the drawer: it gets the focus back. */
    stepsButton?: HTMLButtonElement | undefined;
  }
  let { place, waiting, onpick, stepsButton = $bindable() }: Props = $props();

  const items = $derived<{ id: PhonePlace; icon: IconName; label: string }[]>([
    { id: "tasks", icon: "board", label: T("Задачи", "Tasks") },
    { id: "steps", icon: "steps", label: T("Шаги", "Steps") },
    { id: "events", icon: "clock", label: T("События", "Events") },
    { id: "more", icon: "more", label: T("Ещё", "More") },
  ]);
</script>

{#snippet inside(icon: IconName, label: string, count: number)}
  <span class="icon"><Icon name={icon} size={20} /><Count value={count} title={T(`Ждут вас: ${count}`, `Waiting for you: ${count}`)} /></span>{label}
{/snippet}

<nav aria-label={T("Разделы панели", "Panel sections")}>
  {#each items as { id, icon, label } (id)}
    {#if id === "steps"}
      <button type="button" bind:this={stepsButton} aria-controls="dock-steps" aria-expanded={place === "steps"} onclick={() => onpick(id)}>{@render inside(icon, label, waiting)}</button>
    {:else}
      <button type="button" aria-current={place === id ? "page" : undefined} aria-haspopup={id === "more" ? "dialog" : undefined} onclick={() => onpick(id)}>{@render inside(icon, label, 0)}</button>
    {/if}
  {/each}
</nav>

<style>
  nav {
    position: relative; z-index: 32; flex: none; height: var(--bar-h); display: flex; background: var(--surface); border-top: 1px solid var(--rule); padding-bottom: env(safe-area-inset-bottom);
  }
  button {
    flex: 1; min-width: 0; display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 3px; padding: 4px; border: 0;
    background: transparent; color: var(--muted); font: inherit; font-size: 12px; font-weight: 500; line-height: 1.2; cursor: pointer;
  }
  button:focus-visible { outline-offset: -3px; }
  .icon { position: relative; display: flex; padding: 3px 16px; border-radius: 13px; }
  .icon :global(.count) { position: absolute; top: -1px; left: calc(50% + 6px); }
  :is([aria-current="page"], [aria-expanded="true"]) { color: var(--ink); font-weight: 650; }
  :is([aria-current="page"], [aria-expanded="true"]) .icon { background: var(--step); }
</style>
