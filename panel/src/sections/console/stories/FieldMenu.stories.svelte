<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import type { ComponentProps } from "svelte";
  import { toast } from "../../../kit/toast.svelte.ts";
  import { T } from "../../../lib/lang.svelte.ts";
  import FieldMenu, { NO_FORMATS, type FieldAction } from "../chat/FieldMenu.svelte";
  import Typed from "../chat/Typed.svelte";

  type Args = ComponentProps<typeof FieldMenu>;

  const SAMPLE = "> Колонка с датой оплаты добавлена\nСделай **десять** строк в `search/suggest.py`";

  const { Story } = defineMeta({
    title: "Console/Field context menu",
    component: FieldMenu,
    parameters: { layout: "fullscreen" },
    args: {
      x: 112,
      y: 72,
      hasSelection: true,
      hasText: true,
      canUndo: true,
      canRedo: false,
      canCopy: true,
      canPaste: true,
      canAttach: true,
      active: { ...NO_FORMATS, bold: true },
      autofocus: false,
      onaction: (action: FieldAction) => toast(`${T("Выбрано", "Selected")}: ${action}`),
      onclose: () => undefined,
    },
  });
</script>

<script lang="ts">
  let menu = $state<{ x: number; y: number } | null>(null);
  let active = $state({ ...NO_FORMATS, bold: true });

  function openMenu(event: MouseEvent) {
    event.preventDefault();
    menu = { x: event.clientX, y: event.clientY };
  }

  function handleAction(action: FieldAction) {
    if (action === "bold" || action === "code" || action === "codeBlock" || action === "quote") {
      active = { ...active, [action]: !active[action] };
    }
    toast(`${T("Действие", "Action")}: ${action}`);
  }
</script>

{#snippet stage(args: Args, text = SAMPLE, attached = false)}
  <div class="stage">
    <div class="composer">
      {#if attached}
        <div class="files">
          <span class="chip">pasted.txt <span>×</span></span>
        </div>
      {/if}
      <div class="mock-field">
        {#if text}<Typed {text} />{:else}<span class="placeholder">{T("Сообщение в сессию…", "Message to the session…")}</span>{/if}
      </div>
      <div class="hint">{T("Enter — отправить · Shift+Enter — новая строка", "Enter — send · Shift+Enter — new line")}</div>
    </div>
    <FieldMenu {...args} />
  </div>
{/snippet}

<Story name="Selection with active bold">
  {#snippet template(args)}{@render stage(args as Args, SAMPLE, true)}{/snippet}
</Story>

<Story name="Empty field" args={{ hasSelection: false, hasText: false, canUndo: false, canRedo: false, active: NO_FORMATS }}>
  {#snippet template(args)}{@render stage(args as Args, "")}{/snippet}
</Story>

<Story name="Without attachments (edit or answer)" args={{ canAttach: false, canRedo: true, active: { ...NO_FORMATS, quote: true, code: true } }}>
  {#snippet template(args)}{@render stage(args as Args)}{/snippet}
</Story>

<Story name="Clipboard unavailable" args={{ canCopy: false, canPaste: false, hasSelection: false, canUndo: false, canRedo: false, active: NO_FORMATS }}>
  {#snippet template(args)}{@render stage(args as Args)}{/snippet}
</Story>

<Story name="Interactive (right-click the field)">
  {#snippet template()}
    <div class="stage">
      <!-- svelte-ignore a11y_no_static_element_interactions -->
      <div class="composer interactive" oncontextmenu={openMenu}>
        <div class="mock-field"><Typed text={SAMPLE} /></div>
        <div class="hint">{T("Нажмите ПКМ по полю, чтобы открыть меню", "Right-click the field to open the menu")}</div>
      </div>
      {#if menu}
        <FieldMenu x={menu.x} y={menu.y} hasSelection={true} hasText={true} canUndo={true} canRedo={true} canPaste={true} canAttach={true}
          {active} onaction={handleAction} onclose={() => (menu = null)} />
      {/if}
    </div>
  {/snippet}
</Story>

<style>
  .stage { min-height: 420px; padding: 28px 32px; background: var(--bg); font-size: 13.5px; line-height: 1.5; }
  .composer {
    max-width: 620px; background: var(--surface); border-radius: 16px; box-shadow: 0 0 0 1px var(--line-strong);
    padding: 10px 14px 8px; display: flex; flex-direction: column; gap: 6px;
  }
  .interactive { cursor: context-menu; }
  .files { display: flex; gap: 6px; }
  .chip {
    display: inline-flex; align-items: center; gap: 6px; background: var(--surface-2); border-radius: 6px;
    padding: 2px 8px; font-size: 12px; color: var(--ink);
  }
  .chip span { color: var(--muted); }
  .mock-field { min-height: 52px; color: var(--ink); }
  .placeholder { color: var(--faint); }
  .hint { font-size: 11.5px; color: var(--faint); }
</style>
