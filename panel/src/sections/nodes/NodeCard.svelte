<script lang="ts">
  import Button from "../../kit/Button.svelte";
  import { fullTime } from "../../lib/format.ts";
  import { T } from "../../lib/lang.svelte.ts";
  import { approvedText, seenText, statusText } from "./texts.ts";
  import type { ServerNode } from "./types.ts";

  /** A node on a phone, in place of its row in the table. */
  interface Props {
    node: ServerNode;
    /** The new name while the user edits it; null: the name is only shown. */
    name?: string | null;
    onrename: () => void;
    onrevoke: () => void;
    onsave: () => void;
    oncancel: () => void;
  }
  let { node, name = $bindable(null), onrename, onrevoke, onsave, oncancel }: Props = $props();
  const title = $derived(node.name || node.id);
</script>

<article aria-label={title}>
  {#if name === null}
    <div class="head"><i class={{ online: node.online }}></i><h3>{title}</h3><span class={["status", node.status === "outdated" && "wait"]}>{statusText(node)}</span></div>
  {:else}
    <!-- svelte-ignore a11y_autofocus -->
    <input maxlength="64" autofocus bind:value={name} aria-label={T("Имя ноды", "Node name")} enterkeyhint="done" onkeydown={(event) => (event.key === "Enter" ? onsave() : event.key === "Escape" && oncancel())} />
  {/if}
  <dl>
    <dt>{T("В сети", "Online")}</dt><dd>{seenText(node)}</dd>
    <dt>{T("Версия", "Version")}</dt><dd>{node.plugin_version || "—"}</dd>
    <dt>{T("Ключ", "Key")}</dt><dd class="mono">{node.fingerprint}</dd>
    <dt>{T("Создана", "Created")}</dt><dd>{fullTime(node.created_at)}{#if node.approved_at}<br />{approvedText(node)}{/if}</dd>
  </dl>
  <div class="actions">
    {#if name === null}
      <Button onclick={onrename}>{T("Переименовать", "Rename")}</Button>
      <Button variant="danger" onclick={onrevoke}>{T("Отозвать", "Revoke")}</Button>
    {:else}
      <Button onclick={oncancel}>{T("Отмена", "Cancel")}</Button>
      <Button variant="primary" onclick={onsave}>{T("Сохранить", "Save")}</Button>
    {/if}
  </div>
</article>

<style>
  article { display: flex; flex-direction: column; gap: 12px; padding: 14px 16px 16px; background: var(--surface); border-radius: 12px; }
  .head { display: flex; align-items: center; gap: 8px; min-width: 0; }
  i { flex: none; width: 10px; height: 10px; border-radius: 50%; background: var(--track); }
  .online { background: var(--done); }
  h3 { flex: 1; min-width: 0; margin: 0; font-size: 16px; font-weight: 650; overflow-wrap: anywhere; }
  .status { flex: none; font-size: 12.5px; font-weight: 500; color: var(--muted); }
  .wait { color: var(--w-wait); }
  dl { margin: 0; display: grid; grid-template-columns: auto minmax(0, 1fr); gap: 5px 14px; font-size: 13.5px; }
  dt { color: var(--muted); }
  dd { margin: 0; overflow-wrap: anywhere; }
  .mono { font-family: var(--mono); font-size: 12.5px; line-height: 1.6; }
  .actions { display: flex; gap: 8px; }
  .actions :global(.btn) { flex: 1; min-height: 44px; font-size: 14px; }
  input { width: 100%; min-height: 44px; padding: 0 12px; font-size: 16px; }
</style>
