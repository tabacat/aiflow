<script lang="ts">
  import Dialog from "../../../kit/Dialog.svelte";
  import { T } from "../../../lib/lang.svelte.ts";
  import { rightText, touchText } from "./texts.ts";
  import type { PluginPackage } from "./types.ts";

  /** What the user agrees to before a package is installed or an update gets new rights. */
  let { plugin, onclose, onagree }: { plugin: PluginPackage; onclose: () => void; onagree: () => Promise<void | string> | void } = $props();
  const { name, version, from, source, rights, added = [], touches } = $derived(plugin);
</script>

<Dialog title={from ? T(`Обновить ${name} до ${version}?`, `Update ${name} to ${version}?`) : T(`Установить ${name} ${version}?`, `Install ${name} ${version}?`)}
  submit={from ? T("Согласен, обновить", "I agree, update") : T("Доверяю, установить", "I trust it, install")} {onclose} onsubmit={onagree}>
  <p class="source">{source}</p>
  <div>
    <h3>{T("Плагин сможет", "The plugin will be able to")}</h3>
    {#if rights.length}
      <ul>{#each rights as right (right)}<li>{rightText(right)}{#if added.includes(right)}<span class="new">{T("новое", "new")}</span>{/if}</li>{/each}</ul>
    {:else}
      <p>{T("Прав в aiflow он не просит.", "It asks for no rights in aiflow.")}</p>
    {/if}
  </div>
  <div class="warning">
    <b>{T("Это программа, а не страница в песочнице", "This is a program, not a page in a sandbox")}</b>
    <p>{T("Права выше ограничивают только доступ к aiflow. Сам код работает от вашего имени и может читать файлы, выходить в сеть и запускать программы. Ставьте только то, чему доверяете.",
      "The rights above limit only the access to aiflow. The code itself runs as you and can read files, use the network and start programs. Install only what you trust.")}</p>
    {#if touches.length}<p>{T("Проверка кода нашла: ", "The check of the code found: ")}{touches.map(touchText).join(", ")}.</p>{/if}
  </div>
  <p>{T("Одобрять планы, мержить и менять настройки безопасности через aiflow плагины не могут.", "Plugins cannot approve plans, merge or change security settings through aiflow.")}</p>
</Dialog>

<style>
  .source { font-size: 12.5px; color: var(--muted); overflow-wrap: anywhere; }
  h3 { margin: 0 0 6px; font-size: 13px; font-weight: 600; }
  ul { margin: 0; padding-left: 18px; font-size: 13.5px; line-height: 1.6; color: var(--ink-2); }
  .new { margin-left: 8px; font-size: 11px; font-weight: 600; color: var(--st-warn); background: var(--tl-warn-bg); border-radius: 4px; padding: 1px 6px; }
  .warning { display: flex; flex-direction: column; gap: 4px; background: var(--tl-warn-bg); border-radius: 8px; padding: 10px 12px; }
  .warning b { font-size: 13px; font-weight: 600; color: var(--st-warn); }
</style>
