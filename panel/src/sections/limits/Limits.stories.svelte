<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import SectionStory from "../../fixtures/SectionStory.svelte";
  import { LimitsCard } from "./index.ts";

  const { Story } = defineMeta({ title: "Sections/Limits/Card of the left column", component: SectionStory, args: { Section: LimitsCard } });
</script>

<!-- The toolbar's mode "Server" shows the subscriptions of two computers. -->
<Story name="Card" />
<Story name="No data" args={{ mode: "local", change: (state) => (state.limits = null) }} />
