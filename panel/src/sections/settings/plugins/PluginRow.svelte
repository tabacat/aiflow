<script lang="ts">
  import type { ComponentProps } from "svelte";
  import Button from "../../../kit/Button.svelte";
  import Checkbox from "../../../kit/Checkbox.svelte";
  import Dialog from "../../../kit/Dialog.svelte";
  import Field from "../../../kit/Field.svelte";
  import Switch from "../../../kit/Switch.svelte";
  import { T } from "../../../lib/lang.svelte.ts";
  import PluginAgents from "./PluginAgents.svelte";
  import { rightText } from "./texts.ts";
  import type { AppPlugin } from "./types.ts";

  /** One installed plugin: its state, its rights and what the user can do with it. */
  interface Props {
    plugin: AppPlugin;
    busy?: boolean;
    onenable: (enabled: boolean) => void;
    onupdate: () => void;
    onrestart: () => void;
    onlog: () => void;
    onremove: (data: boolean) => void;
    /** The new largest number of unfinished tasks (null: the field is empty); a text is a refusal. */
    onlimit: (value: number | null) => Promise<string | void> | void;
    /** What the agents run on, and the change of it. */
    clis: ComponentProps<typeof PluginAgents>["clis"];
  }
  let { plugin, busy = false, onenable, onupdate, onrestart, onlog, onremove, onlimit, clis }: Props = $props();
  let removing = $state(false);
  let data = $state(false);
  /** What is typed stays after a refusal. */
  let limit = $derived<number | null | undefined>(plugin.task_limit);
  let refused = $state("");
  const saveLimit = async (): Promise<void> => void (refused = (await onlimit(limit ?? null)) || "");

  const WORDS = $derived({
    running: T("работает", "running"), starting: T("запускается…", "starting…"), off: T("выключен", "off"), failed: T("остановлен после сбоев", "stopped after failures"),
    incompatible: T("несовместим", "not compatible"), consent: T("ждёт согласия", "needs your consent"),
  });
</script>

<div class="row" role="group" aria-label={plugin.name}>
  <div class="top">
    <span class="main">
      <span class="name">{plugin.name}<span class="chip {plugin.state}"><span class="dot"></span>{WORDS[plugin.state]}</span></span>
      <span class="detail">{plugin.description}</span>
      <span class="detail">{T("версия ", "version ")}{plugin.version} · {plugin.source}</span>
    </span>
    <Switch checked={plugin.enabled} disabled={busy || plugin.state === "incompatible"} label={T(`Включить ${plugin.name}`, `Turn on ${plugin.name}`)} onchange={onenable} />
  </div>
  <div class="detail"><b>{T("Права: ", "Rights: ")}</b>{plugin.rights.map(rightText).join(", ") || T("не просит", "asks for none")}</div>
  {#if plugin.tools?.length}
    <div class="detail"><b>{T("Инструменты для агентов плагинов: ", "Tools for plugin agents: ")}</b>{plugin.tools.map(({ name, access }) => (access === "write" ? T(`${name} (меняет данные)`, `${name} (changes data)`) : name)).join(", ")}</div>
  {/if}
  <PluginAgents agents={plugin.agents} checks={plugin.checks} small {clis} />
  {#if plugin.task_limit !== undefined}
    <div class="limit">
      <label class="detail" for="limit-{plugin.id}">{T("Незаконченных задач одновременно, не больше", "Unfinished tasks at the same time, at most")}</label>
      <Field id="limit-{plugin.id}" type="number" min="1" max="100" width="72px" aria-invalid={!!refused} bind:value={limit} onchange={saveLimit} />
    </div>
    {#if refused}<span class="error" role="alert">{refused}</span>{/if}
  {/if}
  {#if plugin.state === "consent"}
    <div class="note">{T("Новой версии нужно ваше согласие. До него работает прежняя.", "The new version needs your consent. The old one runs until then.")}</div>
  {:else if plugin.error}
    <div class="failure">{plugin.error}</div>
  {/if}
  <div class="actions">
    {#if plugin.latest}
      <Button size="s" variant="primary" disabled={busy} onclick={onupdate}>{plugin.state === "consent" ? T("Посмотреть, что нового", "See what is new") : T(`Обновить до ${plugin.latest}`, `Update to ${plugin.latest}`)}</Button>
    {/if}
    {#if plugin.state === "failed"}<Button size="s" disabled={busy} onclick={onrestart}>{T("Запустить снова", "Start again")}</Button>{/if}
    <Button size="s" onclick={onlog}>{T("Журнал", "Log")}</Button>
    <Button size="s" disabled={busy} onclick={() => (removing = true)}>{T("Удалить", "Remove")}</Button>
  </div>
</div>

{#if removing}
  <Dialog title={T(`Удалить ${plugin.name}?`, `Remove ${plugin.name}?`)} submit={T("Удалить", "Remove")} danger onclose={() => (removing = false)} onsubmit={() => onremove(data)}>
    <p>{T("Плагин остановится. Задачи, которые он поставил, останутся в очереди.", "The plugin stops. The tasks that it queued stay in the queue.")}</p>
    <Checkbox bind:checked={data}>{T("Удалить и его данные и ключи", "Delete its data and keys too")}</Checkbox>
  </Dialog>
{/if}

<style>
  .row { border: 1px solid var(--rule); border-radius: 10px; padding: 14px 16px; display: flex; flex-direction: column; gap: 10px; }
  .top { display: flex; align-items: flex-start; gap: 12px; }
  .main { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: 2px; }
  .name { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; font-size: 14px; font-weight: 650; }
  .chip { display: inline-flex; align-items: center; gap: 6px; font-size: 12px; font-weight: 600; border-radius: 999px; padding: 2px 9px; color: var(--muted); background: var(--line); }
  .dot { width: 6px; height: 6px; border-radius: 50%; background: currentColor; }
  .running { color: var(--st-ok); background: var(--tl-ok-bg); }
  .starting { color: var(--run); background: var(--st-badge); }
  .failed, .incompatible { color: var(--w-fail); background: var(--tl-err-bg); }
  .consent { color: var(--st-warn); background: var(--tl-warn-bg); }
  .detail { font-size: 12.5px; color: var(--muted); overflow-wrap: anywhere; }
  .detail b { font-weight: 600; color: var(--ink-2); }
  .limit { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
  .limit :global(input[aria-invalid="true"]) { border-color: var(--w-fail); }
  .error { font-size: 12.5px; color: var(--w-fail); }
  .actions { display: flex; gap: 8px; flex-wrap: wrap; }
  .note { font-size: 12.5px; color: var(--ink-2); background: var(--tl-note-bg); border-radius: 8px; padding: 8px 12px; }
  .failure { font-size: 12.5px; color: var(--fail-text); background: var(--tl-err-bg); border-radius: 8px; padding: 8px 12px; overflow-wrap: anywhere; }
</style>
