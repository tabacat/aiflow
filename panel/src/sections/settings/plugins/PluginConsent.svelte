<script lang="ts">
  import Checkbox from "../../../kit/Checkbox.svelte";
  import Dialog from "../../../kit/Dialog.svelte";
  import { T } from "../../../lib/lang.svelte.ts";
  import PluginAgents from "./PluginAgents.svelte";
  import { rightText, touchText } from "./texts.ts";
  import type { PluginPackage } from "./types.ts";

  /** What the user agrees to before a package is installed or an update gets new rights or more for its agents. */
  let { plugin, onclose, onagree }: { plugin: PluginPackage; onclose: () => void; onagree: () => Promise<void | string> | void } = $props();
  const { name, version, from, source, rights, critical = [], added = [], tools = [], agents, checks, cli, touches } = $derived(plugin);
  const usual = $derived(rights.filter((right) => !critical.includes(right)));
  let understood = $state(false);
</script>

{#snippet list(items: string[])}
  <ul>{#each items as right (right)}<li>{rightText(right)}{#if added.includes(right)}<span class="mark new">{T("новое", "new")}</span>{/if}</li>{/each}</ul>
{/snippet}

<Dialog title={from ? T(`Обновить ${name} до ${version}?`, `Update ${name} to ${version}?`) : T(`Установить ${name} ${version}?`, `Install ${name} ${version}?`)}
  submit={from ? T("Согласен, обновить", "I agree, update") : T("Доверяю, установить", "I trust it, install")} ready={!critical.length || understood} {onclose} onsubmit={onagree}>
  <p class="source">{source}</p>
  <div>
    <h3>{T("Плагин сможет", "The plugin will be able to")}</h3>
    {#if usual.length}
      {@render list(usual)}
    {:else}
      <p>{T("Обычных прав в aiflow он не просит.", "It asks for no usual rights in aiflow.")}</p>
    {/if}
  </div>
  {#if tools.length}
    <div>
      <h3>{T("Инструменты для агентов плагинов", "Tools for plugin agents")}</h3>
      <ul>
        {#each tools as tool (tool.name)}
          <li><b class="tool">{tool.name}</b>: {tool.description}{#if tool.access === "write"}<span class="mark new">{T("меняет данные", "changes data")}</span>{/if}{#if tool.shared}<span class="mark">{T("доступен другим плагинам", "open to other plugins")}</span>{/if}</li>
        {/each}
      </ul>
    </div>
  {/if}
  <PluginAgents {agents} {checks} />
  {#if cli}
    <div>
      <h3>{T("Интеграция CLI", "CLI integration")}</h3>
      <ul>
        <li>
          <b class="tool">{cli.name}</b> ({cli.id}):
          {[
            cli.capabilities.session && T("сессии", "sessions"),
            cli.capabilities.reviews && T("ревью", "reviews"),
            cli.capabilities.compact && T("сжатие", "compact"),
            cli.capabilities.rewind && T("откат", "rewind"),
          ].filter(Boolean).join(", ") || T("базовые команды", "basic commands")}
        </li>
      </ul>
    </div>
  {/if}
  {#if critical.length}
    <div class="critical">
      <b>{T("Плагин сможет решать за вас", "The plugin will be able to decide for you")}</b>
      {@render list(critical)}
      <p>{T("Это будет происходить без вопроса к вам. Ошибка плагина может отправить в работу или в основную ветку то, чего вы не видели.",
        "This happens without a question to you. A mistake of the plugin can start work or put into the base branch what you have not seen.")}</p>
      <Checkbox bind:checked={understood}>{T("Понимаю и разрешаю", "I understand and allow this")}</Checkbox>
    </div>
  {/if}
  <div class="warning">
    <b>{T("Это программа, а не страница в песочнице", "This is a program, not a page in a sandbox")}</b>
    <p>{T("Права выше ограничивают только доступ к aiflow. Сам код работает от вашего имени и может читать файлы, выходить в сеть и запускать программы. Ставьте только то, чему доверяете.",
      "The rights above limit only the access to aiflow. The code itself runs as you and can read files, use the network and start programs. Install only what you trust.")}</p>
    {#if touches.length}<p>{T("Проверка кода нашла: ", "The check of the code found: ")}{touches.map(touchText).join(", ")}.</p>{/if}
  </div>
  {#if !critical.length}<p>{T("Прав одобрять планы, открывать защищённые пути, доводить PR до мержа и менять настройки безопасности плагин не просит.", "The plugin does not ask for the rights to approve plans, open protected paths, bring pull requests to the merge or change security settings.")}</p>{/if}
</Dialog>

<style>
  .source { font-size: 12.5px; color: var(--muted); overflow-wrap: anywhere; }
  h3 { margin: 0 0 6px; font-size: 13px; font-weight: 600; }
  ul { margin: 0; padding-left: 18px; font-size: 13.5px; line-height: 1.6; color: var(--ink-2); }
  li { overflow-wrap: anywhere; }
  .mark { margin-left: 8px; font-size: 11px; font-weight: 600; color: var(--muted); background: var(--line); border-radius: 4px; padding: 1px 6px; }
  .new { color: var(--st-warn); background: var(--tl-warn-bg); }
  .warning, .critical { display: flex; flex-direction: column; gap: 4px; background: var(--tl-warn-bg); border-radius: 8px; padding: 10px 12px; }
  .critical { background: var(--tl-err-bg); gap: 6px; }
  b { font-size: 13px; font-weight: 600; color: var(--st-warn); }
  .tool { color: inherit; }
  .critical b { color: var(--w-fail); }
</style>
