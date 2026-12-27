<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import PhoneStage from "./PhoneStage.svelte";

  /** The page of the server on a phone. The width comes from the viewport of the toolbar. */
  const { Story } = defineMeta({
    title: "Frame/Phone", component: PhoneStage, parameters: { layout: "fullscreen" }, globals: { mode: "server", viewport: { value: "mobile1", isRotated: false } },
  });
  const MORE = /^(Ещё|More)$/;
</script>

<Story name="Board" />
<Story name="Projects" args={{ press: [/^(Все проекты|All projects)$/] }} />
<Story name="Steps" args={{ press: [/^\d*(Шаги|Steps)$/] }} />
<Story name="More" args={{ press: [MORE] }} />
<Story name="More, no connection" args={{ press: [MORE], answers: "once" }} />
<Story name="Events" args={{ tab: "events" }} />
<Story name="Usage" args={{ tab: "usage" }} />
<Story name="Nodes" args={{ tab: "nodes" }} />
<Story name="Nodes, a new name" args={{ tab: "nodes", press: [/^(Переименовать|Rename)$/] }} />
<Story name="Audit log" args={{ tab: "audit" }} />
<Story name="Settings" args={{ tab: "settings" }} />
