<script lang="ts">
  import type { ComponentProps } from "svelte";
  import { MediaQuery } from "svelte/reactivity";
  import { toast } from "../../kit/toast.svelte.ts";
  import { lang, T } from "../../lib/lang.svelte.ts";
  import { getPanel } from "../../lib/panel.svelte.ts";
  import { findTask } from "../../lib/tasks.ts";
  import { goToTask } from "../board/index.ts";
  import { appPlugins } from "../settings/index.ts";
  import { readLook } from "./look.ts";
  import PluginFrame from "./PluginFrame.svelte";

  /** The tab of the plugin `id`: what the state says about it, and the talk with its page. */
  let { id }: { id: string } = $props();

  type Status = ComponentProps<typeof PluginFrame>["status"];
  /** A page that has not said by then that it is there has failed, or it has no aiflow.js. */
  const SILENT_MS = 15_000;
  /** The states of a plugin that have no page and say why. */
  const STOPPED = ["off", "failed", "incompatible", "consent"] as const;

  const panel = getPanel();
  const { store, ui } = panel;
  const plugins = appPlugins(panel);

  const plugin = $derived(store.state?.app_plugins?.find((one) => one.id === id));
  // On localhost the page would get the cookie of the panel: cookies do not know ports.
  const foreign = location.hostname !== "127.0.0.1";
  const page = $derived(foreign ? undefined : plugin?.tab?.page);

  let frame = $state<HTMLIFrameElement>();
  let place = $state<HTMLElement>();
  /** How many times the user has asked for the page again. */
  let loads = $state(0);
  const load = $derived(`${loads} ${page}`);
  /** What came of the load `load`. Of an older one it says nothing. */
  let heard = $state.raw<{ load: string; status: "ready" | "silent" } | null>(null);
  const loaded = $derived(heard?.load === load ? heard : null);

  const status = $derived.by((): Status => {
    if (page) return loaded?.status ?? "loading";
    if (foreign && plugin?.tab?.page) return "foreign";
    return STOPPED.find((state) => state === plugin?.state) ?? "starting";
  });

  $effect(() => {
    if (!page) return;
    const asked = load;
    const timer = setTimeout(() => {
      if (heard?.load !== asked) heard = { load: asked, status: "silent" };
    }, SILENT_MS);
    return () => clearTimeout(timer);
  });

  function onmessage({ source, origin, data }: MessageEvent): void {
    if (!page || !source || source !== frame?.contentWindow || origin !== new URL(page).origin) return;
    if (data?.type === "takt:ready" || data?.type === "aiflow:ready") heard = { load, status: "ready" };
    else if ((data?.type === "takt:open-task" || data?.type === "aiflow:open-task") && loaded?.status === "ready") openTask(data.project, data.task);
  }

  /** It only shows something: a page needs no right for it. */
  function openTask(project: unknown, task: unknown): void {
    if (typeof project !== "string" || typeof task !== "string") return;
    if (findTask(store.state, project, task)) goToTask(panel, project, task);
    else toast(T("Этой задачи в панели больше нет", "This task is no longer in the panel"));
  }

  // Each "ready" is a new object: a page that has loaded itself again gets the look again.
  const dark = new MediaQuery("prefers-color-scheme: dark");
  $effect(() => {
    if (!page || loaded?.status !== "ready") return;
    frame?.contentWindow?.postMessage({ type: "takt:look", scheme: dark.current ? "dark" : "light", language: lang(), values: readLook(place!) }, new URL(page).origin);
  });

  /** The page would keep the pointer: the border that the user drags would stop, and a click beside the drawer would not close it. */
  const still = $derived(ui.resizing || (ui.drawer && !ui.beside));
</script>

<svelte:window {onmessage} />

<div bind:this={place}>
  {#key loads}
    <PluginFrame name={plugin?.name ?? id} {status} src={page} error={plugin?.tab?.error} busy={plugins.busy.has(id)} {still} bind:frame
      onenable={() => plugins.enable(id, true)} onrestart={() => plugins.restart(id)} onreload={() => loads++} onsettings={() => ui.openSettings("plugins")} />
  {/key}
</div>

<style>
  div { height: 100%; }
</style>
