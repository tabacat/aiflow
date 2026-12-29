<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { T } from "../lib/lang.svelte.ts";
  import Icon from "./Icon.svelte";
  import type { MenuItem } from "./MenuList.svelte";
  import Submenu from "./Submenu.svelte";
  import { toast } from "./toast.svelte.ts";

  /** Draft look of the cascading "Move" submenu inside a tab context menu. */
  const { Story } = defineMeta({ title: "Kit/Submenu" });
</script>

<script lang="ts">
  const pick = (label: string) => () => toast(label);

  const baseMoves = $derived<MenuItem[]>([
    { label: T("Прикрепить слева", "Dock left"), run: pick(T("Прикрепить слева", "Dock left")) },
    { label: T("Прикрепить справа", "Dock right"), run: pick(T("Прикрепить справа", "Dock right")) },
    { label: T("Прикрепить сверху", "Dock at the top"), run: pick(T("Прикрепить сверху", "Dock at the top")) },
    { label: T("Прикрепить снизу", "Dock at the bottom"), run: pick(T("Прикрепить снизу", "Dock at the bottom")) },
    { label: T("Сверху на всю ширину", "Top, full width"), run: pick(T("Сверху на всю ширину", "Top, full width")) },
    { label: T("Снизу на всю ширину", "Bottom, full width"), run: pick(T("Снизу на всю ширину", "Bottom, full width")) },
    "separator",
    { label: T("Вкладкой к панели «Проекты»", "As a tab of “Projects”"), run: pick(T("Вкладкой к панели «Проекты»", "As a tab of “Projects”")) },
    { label: T("Справа от панели «Проекты»", "Right of “Projects”"), run: pick(T("Справа от панели «Проекты»", "Right of “Projects”")) },
    { label: T("Под панелью «Проекты»", "Below “Projects”"), run: pick(T("Под панелью «Проекты»", "Below “Projects”")) },
    "separator",
    { label: T("Раскладка по умолчанию", "Default layout"), run: pick(T("Раскладка по умолчанию", "Default layout")) },
  ]);

  const detachedMoves = $derived<MenuItem[]>([
    { label: T("Вернуть в панель «Вкладки»", "Back into “Tabs”"), run: pick(T("Вернуть в панель «Вкладки»", "Back into “Tabs”")) },
    ...baseMoves,
  ]);

  let openMain = $state(true);
  let anchorMain = $state<HTMLElement>();
  let pointed = $state<string | null>(null);

  let openDetached = $state(true);
  let anchorDetached = $state<HTMLElement>();

  let openFlipped = $state(true);
  let anchorFlipped = $state<HTMLElement>();
</script>

<Story name="Tab menu, submenu open" asChild>
  <div class="stage">
    <div class="note">
      {pointed ? `${T("Предпросмотр", "Preview")}: ${pointed}` : T("Наведите или нажмите «Переместить»", "Hover or click “Move”")}
    </div>
    <div class="menu" role="menu" aria-label={T("Контекстное меню вкладки", "Tab context menu")}>
      <button type="button" role="menuitem" class="item" onclick={pick(T("Закрыть остальные", "Close other tabs"))}>
        <span>{T("Закрыть остальные", "Close other tabs")}</span>
      </button>
      <div class="separator" role="separator"></div>
      <button type="button" role="menuitem" class="item" onclick={pick(T("Закрепить", "Pin"))}>
        <span>{T("Закрепить", "Pin")}</span>
      </button>
      <div class="separator" role="separator"></div>
      <button type="button" role="menuitem" class={["item", { active: openMain }]}
        aria-haspopup="menu" aria-expanded={openMain} bind:this={anchorMain}
        onclick={() => (openMain = !openMain)}
        onpointerenter={() => (openMain = true)}>
        <span>{T("Переместить", "Move")}</span>
        <span class="arrow" aria-hidden="true"><Icon name="chevron" size={12} /></span>
      </button>
      {#if openMain && anchorMain}
        <Submenu anchor={anchorMain} items={baseMoves} label={T("Переместить", "Move")}
          onclose={() => { openMain = false; pointed = null; }}
          onback={() => { openMain = false; pointed = null; anchorMain?.focus(); }}
          onpoint={(item) => (pointed = item && item !== "separator" ? item.label : null)} />
      {/if}
    </div>
  </div>
</Story>

<Story name="Detached tab menu" asChild>
  <div class="stage">
    <div class="menu" role="menu" aria-label={T("Вынесенная вкладка", "Detached tab")}>
      <button type="button" role="menuitem" class="item" onclick={pick(T("Открепить", "Unpin"))}>
        <span>{T("Открепить", "Unpin")}</span>
      </button>
      <div class="separator" role="separator"></div>
      <button type="button" role="menuitem" class={["item", { active: openDetached }]}
        aria-haspopup="menu" aria-expanded={openDetached} bind:this={anchorDetached}
        onclick={() => (openDetached = !openDetached)}
        onpointerenter={() => (openDetached = true)}>
        <span>{T("Переместить", "Move")}</span>
        <span class="arrow" aria-hidden="true"><Icon name="chevron" size={12} /></span>
      </button>
      {#if openDetached && anchorDetached}
        <Submenu anchor={anchorDetached} items={detachedMoves} label={T("Переместить", "Move")}
          onclose={() => (openDetached = false)}
          onback={() => { openDetached = false; anchorDetached?.focus(); }} />
      {/if}
    </div>
  </div>
</Story>

<Story name="Near right edge (flipped left)" asChild>
  <div class="stage right">
    <div class="menu" role="menu" aria-label={T("У правого края", "Near right edge")}>
      <button type="button" role="menuitem" class="item" onclick={pick(T("Закрыть остальные", "Close other tabs"))}>
        <span>{T("Закрыть остальные", "Close other tabs")}</span>
      </button>
      <div class="separator" role="separator"></div>
      <button type="button" role="menuitem" class="item" onclick={pick(T("Закрепить", "Pin"))}>
        <span>{T("Закрепить", "Pin")}</span>
      </button>
      <div class="separator" role="separator"></div>
      <button type="button" role="menuitem" class={["item", { active: openFlipped }]}
        aria-haspopup="menu" aria-expanded={openFlipped} bind:this={anchorFlipped}
        onclick={() => (openFlipped = !openFlipped)}
        onpointerenter={() => (openFlipped = true)}>
        <span>{T("Переместить", "Move")}</span>
        <span class="arrow" aria-hidden="true"><Icon name="chevron" size={12} /></span>
      </button>
      {#if openFlipped && anchorFlipped}
        <Submenu anchor={anchorFlipped} items={baseMoves} label={T("Переместить", "Move")}
          onclose={() => (openFlipped = false)}
          onback={() => { openFlipped = false; anchorFlipped?.focus(); }} />
      {/if}
    </div>
  </div>
</Story>

<Story name="Disabled items" asChild>
  <div class="stage">
    <div class="menu" role="menu" aria-label={T("Недоступные пункты", "Disabled items")}>
      <button type="button" role="menuitem" class="item" disabled>
        <span>{T("Закрыть остальные", "Close other tabs")}</span>
      </button>
      <div class="separator" role="separator"></div>
      <button type="button" role="menuitem" class="item" onclick={pick(T("Закрепить", "Pin"))}>
        <span>{T("Закрепить", "Pin")}</span>
      </button>
      <div class="separator" role="separator"></div>
      <button type="button" role="menuitem" class="item" disabled aria-haspopup="menu" aria-expanded={false}>
        <span>{T("Переместить", "Move")}</span>
        <span class="arrow" aria-hidden="true"><Icon name="chevron" size={12} /></span>
      </button>
    </div>
  </div>
</Story>

<style>
  .stage { padding: 32px; min-height: 460px; display: flex; flex-direction: column; align-items: flex-start; gap: 12px; }
  .stage.right { align-items: flex-end; }
  .note { font-size: 12.5px; color: var(--faint); }
  .menu {
    width: 230px; display: flex; flex-direction: column; background: var(--surface); border-radius: 10px; padding: 6px;
    box-shadow: var(--sh-menu); font-size: 13.5px;
  }
  .item {
    font: inherit; cursor: pointer; display: inline-flex; align-items: center; justify-content: space-between; gap: 8px; background: none; border: 0;
    border-radius: 6px; padding: 8px 10px; min-height: 36px; font-size: 13.5px; font-weight: 400; color: var(--ink); text-align: left; line-height: 1.3;
  }
  .item:hover:not(:disabled), .item.active { background: var(--surface-2); }
  .item:focus-visible { outline: none; background: var(--menu-focus); box-shadow: var(--ring-item); }
  .item:disabled { opacity: .45; cursor: not-allowed; }
  .arrow { flex: none; display: inline-flex; color: var(--faint); }
  .separator { height: 1px; background: var(--line); margin: 4px 0; }
  :global([data-phone]) .item { min-height: var(--tap); font-size: 14.5px; }
</style>
