<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { T } from "../lib/lang.svelte.ts";
  import MenuList, { type MenuItem } from "./MenuList.svelte";
  import { toast } from "./toast.svelte.ts";

  /** Cascading "Move" submenu inside a tab context menu. */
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

  const tabItems = $derived<MenuItem[]>([
    { label: T("Закрыть остальные", "Close other tabs"), run: pick(T("Закрыть остальные", "Close other tabs")) },
    "separator",
    { label: T("Закрепить", "Pin"), run: pick(T("Закрепить", "Pin")) },
    "separator",
    { label: T("Переместить", "Move"), items: baseMoves },
  ]);

  const detachedItems = $derived<MenuItem[]>([
    { label: T("Открепить", "Unpin"), run: pick(T("Открепить", "Unpin")) },
    "separator",
    { label: T("Переместить", "Move"), items: detachedMoves },
  ]);

  const disabledItems = $derived<MenuItem[]>([
    { label: T("Закрыть остальные", "Close other tabs"), disabled: true, run: pick(T("Закрыть остальные", "Close other tabs")) },
    "separator",
    { label: T("Закрепить", "Pin"), run: pick(T("Закрепить", "Pin")) },
    "separator",
    { label: T("Переместить", "Move"), disabled: true, items: baseMoves },
  ]);

  let pointed = $state<string | null>(null);
  const noop = () => undefined;
</script>

<Story name="Tab menu, submenu open" asChild>
  <div class="stage">
    <div class="note">
      {pointed ? `${T("Предпросмотр", "Preview")}: ${pointed}` : T("Наведите или нажмите «Переместить»", "Hover or click “Move”")}
    </div>
    <div class="box">
      <MenuList items={tabItems} label={T("Контекстное меню вкладки", "Tab context menu")} onclose={noop}
        onpoint={(item) => (pointed = item && item !== "separator" ? item.label : null)} />
    </div>
  </div>
</Story>

<Story name="Detached tab menu" asChild>
  <div class="stage">
    <div class="box">
      <MenuList items={detachedItems} label={T("Вынесенная вкладка", "Detached tab")} onclose={noop} />
    </div>
  </div>
</Story>

<Story name="Near right edge (flipped left)" asChild>
  <div class="stage right">
    <div class="box">
      <MenuList items={tabItems} label={T("У правого края", "Near right edge")} onclose={noop} />
    </div>
  </div>
</Story>

<Story name="Disabled items" asChild>
  <div class="stage">
    <div class="box">
      <MenuList items={disabledItems} label={T("Недоступные пункты", "Disabled items")} onclose={noop} />
    </div>
  </div>
</Story>

<style>
  .stage { padding: 32px; min-height: 460px; display: flex; flex-direction: column; align-items: flex-start; gap: 12px; }
  .stage.right { align-items: flex-end; }
  .note { font-size: 12.5px; color: var(--faint); }
  .box { width: 230px; }
</style>
