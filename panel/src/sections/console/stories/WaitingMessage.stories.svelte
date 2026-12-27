<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import type { ComponentProps } from "svelte";
  import OwnMessage from "../chat/OwnMessage.svelte";
  import WaitingMessage from "../chat/WaitingMessage.svelte";

  type Args = ComponentProps<typeof WaitingMessage>;
  const FROM = "Координатор · очередь aiflow";
  const AMENDMENT = "The user amended task `search-suggest`:\n\nAmendment 1 (user, 2026-12-26 14:05):\nПодсказки нужны и для **пустого запроса**: покажи последние пять.";
  const nothing = () => {};

  const { Story } = defineMeta({
    title: "Console/Message that waits", component: WaitingMessage, parameters: { layout: "fullscreen" },
    args: { text: "И проверь пустой запрос", ontakeback: nothing, onsendnow: nothing },
  });
</script>

{#snippet question()}
  <div class="ask"><b>Сессия спрашивает</b><span>Какой индекс взять?</span><span class="options"><i>Новый</i><i>Старый</i></span></div>
{/snippet}
{#snippet stage(messages: Args[], width = 760, asks = false)}
  <div class="column" style:width="{width}px">
    <OwnMessage text="Начни со второго замечания" />
    {#if asks}{@render question()}{:else}<div>Смотрю замечания.</div>{/if}
    {#each messages as message, i (i)}<WaitingMessage {...message} />{/each}
  </div>
{/snippet}

<Story name="Amendment during a question" args={{ text: AMENDMENT, from: FROM, waits: "answer", ontakeback: undefined }}>
  {#snippet template(args)}{@render stage([args as Args], 760, true)}{/snippet}
</Story>
<Story name="Amendment during a question, narrow" args={{ text: AMENDMENT, from: FROM, waits: "answer", ontakeback: undefined }}>
  {#snippet template(args)}{@render stage([args as Args], 340, true)}{/snippet}
</Story>
<Story name="Own message during a turn" args={{ waits: "pause" }}>{#snippet template(args)}{@render stage([args as Args])}{/snippet}</Story>
<Story name="Several messages" args={{ waits: "pause" }}>
  {#snippet template(args)}
    {@render stage([
      { text: "И проверь пустой запрос", ontakeback: nothing },
      { ...(args as Args), text: "Потом опиши изменения в документации, на странице о поиске" },
    ])}
  {/snippet}
</Story>
<Story name="Usage limit" args={{ waits: "limit", at: new Date(Date.now() + 2 * 36e5).toISOString() }}>{#snippet template(args)}{@render stage([args as Args])}{/snippet}</Story>
<Story name="Usage limit still in force" args={{ waits: "limit", at: null }}>{#snippet template(args)}{@render stage([args as Args])}{/snippet}</Story>
<Story name="Session stopped before it arrived" args={{ waits: "stopped", onsendnow: undefined, onagain: nothing }}>
  {#snippet template(args)}{@render stage([args as Args])}{/snippet}
</Story>
<Story name="On its way" args={{ waits: "pause", sending: true, taking: true }}>{#snippet template(args)}{@render stage([args as Args])}{/snippet}</Story>
<Story name="Agent starts, or read only" args={{ ontakeback: undefined, onsendnow: undefined }}>{#snippet template(args)}{@render stage([args as Args])}{/snippet}</Story>

<style>
  .column {
    display: flex; flex-direction: column; gap: 10px; box-sizing: border-box; max-width: 100%; min-height: 320px; padding: 16px 18px;
    background: var(--surface); box-shadow: 0 0 0 1px var(--line); font-size: 13.5px; line-height: 1.55;
  }
  .ask { display: flex; flex-direction: column; gap: 6px; padding: 10px 12px; border-radius: 12px; background: var(--wait-fill); color: var(--wait-text); }
  .options { display: flex; gap: 6px; }
  .options i { font-style: normal; padding: 3px 10px; border-radius: 8px; background: var(--surface); color: var(--ink); }
</style>
