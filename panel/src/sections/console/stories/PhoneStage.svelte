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
    answers?: "history" | "never" | "error" | "gone" | "none";
    /** Only of the panel on the server: what it says about the chat. */
    channel?: "" | "offline" | "blocked" | "off";
  }
  let { task = "search-suggest", answers = "history", channel = "" }: Props = $props();
  const mode = $derived(channel ? "server" : "local");
  const PROJECT = $derived(mode === "server" ? "n2/shop-api" : "shop-api");

  let tell = () => {};
  function make() {
    const service = new StoryService(() => {
      const state = fixture("console", mode);
      for (const item of state.projects.flatMap((project) => project.tasks ?? []).flatMap((one) => one.session_steps?.items ?? [])) item.chat = true;
      return state;
    });
    const routes: Routes = { ...service.routes };
    if (answers === "none") {
      routes["POST /api/action"] = () => ({ terminal: null, kind: "none" });
    } else if (answers !== "history") {
      routes["GET /api/session/*"] = () => (answers === "never" ? new Promise<object>(() => undefined) : json({ error: "no connection" }, answers === "gone" ? 404 : 503));
    }
    service.connections.live.refuses = channel === "blocked";
    tell = () => {
      for (const chat of service.connections.live.openChats) {
        if (channel === "offline") chat.offline();
        else if (channel === "off") chat.closed("off");
      }
    };
    return fakePanel({ ...routes, "GET /api/session": () => ({}) }, { mode, connections: service.connections });
  }
  const panel = setPanel(make());
  const consoles = getConsoles(panel);
  const tab = $derived(consoles.get(tabKey(PROJECT, task)));
  onMount(() => {
    void panel.store.load().then(() => consoles.open(task ? "open_session" : "open_orchestrator", PROJECT, task));
    if (channel !== "offline" && channel !== "off") return;
    const timer = setTimeout(() => tell(), 300);
    return () => clearTimeout(timer);
  });
</script>

<ConsoleWindows />
{#if tab}<ChatScreen {tab} onback={() => undefined} />{/if}
