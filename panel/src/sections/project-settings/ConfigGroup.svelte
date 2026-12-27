<script lang="ts">
  import type { Snippet } from "svelte";
  import { reveal as light } from "../../kit/reveal.ts";

  /** A group of options with its title. `reveal` scrolls to it and lights it up. */
  let { group, title, children }: { group: string; title: string; children: Snippet } = $props();
  const id = $props.id();
  let place: HTMLElement;
  let heading: HTMLElement;

  export const reveal = (): void => light(place, heading);
</script>

<section aria-labelledby={id} data-group={group} bind:this={place}>
  <h4 {id} tabindex="-1" bind:this={heading}>{title}</h4>
  {@render children()}
</section>

<style>
  section { background: var(--surface); border-radius: 12px; padding: 14px 20px 4px; margin-bottom: 12px; scroll-margin-top: 12px; }
  h4 { margin: 0; font-size: 14.5px; font-weight: 700; line-height: 1.35; border-radius: 4px; }
  :global([data-phone]) section { padding: 12px 14px 2px; }
</style>
