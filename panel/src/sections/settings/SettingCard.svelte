<script lang="ts">
  import type { Snippet } from "svelte";
  import { reveal as light } from "../../kit/reveal.ts";
  import { T } from "../../lib/lang.svelte.ts";

  /** One card of the settings page. `reveal` scrolls to it and lights it up. */
  interface Props {
    id: string;
    section?: string | undefined;
    title: string;
    fresh?: boolean | undefined;
    children: Snippet;
  }
  let { id, section, title, fresh = false, children }: Props = $props();
  let place: HTMLElement;
  let heading: HTMLElement;

  export const reveal = (): void => light(place, heading);
</script>

<section {id} data-section={section} aria-labelledby="{id}-title" bind:this={place}>
  <div class="head"><h2 id="{id}-title" tabindex="-1" bind:this={heading}>{title}</h2>{#if fresh}<span class="new">{T("новое", "new")}</span>{/if}</div>
  {@render children()}
</section>

<style>
  section { background: var(--surface); border-radius: 12px; padding: 18px 22px 20px; display: flex; flex-direction: column; gap: 12px; scroll-margin-top: calc(var(--head-h, 64px) + 32px); }
  .head { display: flex; align-items: baseline; gap: 8px; }
  h2 { margin: 0; font-size: 15px; font-weight: 650; border-radius: 4px; }
  .new { font-size: 12px; color: var(--run); }
  :global([data-phone]) section { padding: 14px 16px 16px; }
</style>
