<script lang="ts">
  import { onMount } from "svelte";
  import { fakePanel, fixture, json, type Routes } from "../../../fixtures/index.ts";
  import { StoryService } from "../../../fixtures/service.ts";
  import { setPanel } from "../../../lib/panel.svelte.ts";
  import ChatScreen from "../ChatScreen.svelte";
  import ConsoleWindows from "../ConsoleWindows.svelte";
  import { getConsoles } from "../consoles.svelte.ts";
  import { tabKey } from "../session.ts";

  /** The chat over the page of a phone. `answers`: what the service says when the page asks for the history. */
  interface Props {
    /** Null: the coordinator of the project. */
    task?: string | null;
    answers?: "history" | "never" | "error";
  }
  let { task = "search-suggest", answers = "history" }: Props = $props();
  const PROJECT = "shop-api";

  function make() {
    const service = new StoryService(() => fixture("console"));
    const routes: Routes = { ...service.routes };
    if (answers !== "history") {
      routes["GET /api/session/*"] = () => (answers === "never" ? new Promise<object>(() => undefined) : json({ error: "no connection" }, 503));
    }
    return fakePanel(routes, { connections: service.connections });
  }
  const panel = setPanel(make());
  const consoles = getConsoles(panel);
  const tab = $derived(consoles.get(tabKey(PROJECT, task)));
  onMount(() => void panel.store.load().then(() => consoles.open(task ? "open_session" : "open_orchestrator", PROJECT, task)));
</script>

<ConsoleWindows />
{#if tab}<ChatScreen {tab} onback={() => undefined} />{/if}
