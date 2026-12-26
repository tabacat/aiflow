<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import PhoneStage from "./PhoneStage.svelte";

  /** The chat of a task or of a coordinator on a phone. The width comes from the viewport of the toolbar. */
  const { Story } = defineMeta({
    title: "Console/Chat on a phone", component: PhoneStage, parameters: { layout: "fullscreen" }, globals: { viewport: { value: "mobile1", isRotated: false } },
  });
</script>

<Story name="Chat of a task" />
<Story name="Coordinator" args={{ task: null }} />
<Story name="Loading" args={{ answers: "never" }} />
<Story name="No connection to the computer" args={{ answers: "error" }} />
