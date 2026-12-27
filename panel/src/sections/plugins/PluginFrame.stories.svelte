<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { lang, T } from "../../lib/lang.svelte.ts";
  import ExamplePage from "./ExamplePage.svelte";
  import PluginFrame from "./PluginFrame.svelte";

  const nothing = () => undefined;
  const { Story } = defineMeta({
    title: "Sections/Plugin tab",
    component: PluginFrame,
    render: frame,
    parameters: { layout: "fullscreen" },
    args: { name: "Acme Board", status: "ready", onenable: nothing, onrestart: nothing, onreload: nothing, onsettings: nothing },
  });
  /** Another story stands for the page of the plugin, in the theme and the language of this one. */
  const page = () =>
    new URL(`iframe.html?id=sections-plugin-tab--example-page&viewMode=story&globals=theme:${document.documentElement.dataset.theme ?? "light"};lang:${lang()}`, location.href).href;
</script>

{#snippet frame(args: import("svelte").ComponentProps<typeof PluginFrame>)}
  <div style:height="100vh"><PluginFrame {...args} src={["loading", "ready", "silent"].includes(args.status) ? page() : undefined} /></div>
{/snippet}

<Story name="Page" />
<Story name="Starting" args={{ status: "starting" }} />
<Story name="Starts again after a failure">
  {#snippet template(args)}{@render frame({ ...args, status: "starting", error: T("Процесс плагина завершился", "The process of the plugin ended") })}{/snippet}
</Story>
<Story name="Loading" args={{ status: "loading" }} />
<Story name="Page does not answer" args={{ status: "silent" }} />
<Story name="Off" args={{ status: "off" }} />
<Story name="Failed">
  {#snippet template(args)}{@render frame({ ...args, status: "failed", error: T("Плагин не отвечает 60 с", "The plugin does not answer for 60 s") })}{/snippet}
</Story>
<Story name="Not compatible">
  {#snippet template(args)}{@render frame({ ...args, status: "incompatible", error: T("Плагин собран для API 2.0, в этом aiflow — 1.1. Обновите aiflow.", "The plugin is built for the API 2.0, this aiflow has 1.1. Update aiflow.") })}{/snippet}
</Story>
<Story name="Waits for consent" args={{ status: "consent" }} />
<Story name="Panel on localhost" args={{ status: "foreign" }} />
<Story name="Example page">
  {#snippet template()}<ExamplePage />{/snippet}
</Story>
