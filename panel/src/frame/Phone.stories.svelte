<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import PhoneStage from "./PhoneStage.svelte";

  /** The page of the server on a phone. The width comes from the viewport of the toolbar. */
  const { Story } = defineMeta({
    title: "Frame/Phone", component: PhoneStage, parameters: { layout: "fullscreen" }, globals: { viewport: { value: "mobile1", isRotated: false } },
  });
</script>

<Story name="Board" />
<Story name="More" args={{ more: true }} />
<Story name="More, no connection" args={{ more: true, offline: true }} />
<Story name="Events" args={{ tab: "events" }} />
<Story name="Usage" args={{ tab: "usage" }} />
<Story name="Nodes" args={{ tab: "nodes" }} />
<Story name="Nodes, a new name" args={{ tab: "nodes", renaming: true }} />
<Story name="Audit log" args={{ tab: "audit" }} />
