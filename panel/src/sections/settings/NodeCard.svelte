<script lang="ts">
  import Button from "../../kit/Button.svelte";
  import Checkbox from "../../kit/Checkbox.svelte";
  import Dialog from "../../kit/Dialog.svelte";
  import { toast } from "../../kit/toast.svelte.ts";
  import { toastFailure } from "../../lib/api.ts";
  import { T } from "../../lib/lang.svelte.ts";
  import { getPanel } from "../../lib/panel.svelte.ts";
  import type { ChatLink } from "../../lib/types.ts";
  import { machine } from "./machine.svelte.ts";

  /** The connection of this computer to an aiflow server. */
  const panel = getPanel();
  const { api, store } = panel;
  const settings = machine(panel);
  const node = $derived(store.state?.node?.origin ? store.state.node : null);
  const revoked = $derived(node?.status === "revoked");
  const failed = $derived(revoked || !!node?.error);
  const chats = $derived(settings.values?.remote_chats);

  /** `bad`: the user or the owner of the server has to do something. */
  function chatText({ state, error }: ChatLink): { text: string; bad?: boolean } | null {
    switch (state) {
      case "live": return { text: T("Канал чатов открыт.", "The channel for the chats is open.") };
      case "connecting": return { text: T("Канал чатов подключается…", "The channel for the chats is connecting…") };
      case "proxy": return {
        text: T("Прокси сервера не пропускает WebSocket, чаты не работают. Для nginx нужны строки: ", "The proxy of the server lets no WebSocket through, so the chats do not work. nginx needs these lines: ")
          + 'proxy_http_version 1.1; proxy_set_header Upgrade $http_upgrade; proxy_set_header Connection "upgrade";',
        bad: true,
      };
      case "old_server": return { text: T("На сервере старая версия aiflow без чатов: обновите её. Проверка — раз в час.", "The server has an older aiflow without chats: update it. The next check is within an hour."), bad: true };
      case "error": return { text: T("Канал чатов не открылся", "The channel for the chats did not open") + (error ? `: ${error}` : ""), bad: true };
      default: return null;
    }
  }
  const channel = $derived(chats !== false && node?.chats ? chatText(node.chats) : null);

  let address = $state("");
  let joining = $state(false);
  let leaving = $state(false);

  async function join(event: SubmitEvent): Promise<void> {
    event.preventDefault();
    const value = address.trim();
    if (!value || joining) return;
    joining = true;
    try {
      const { status } = await api.action<{ status?: string }>({ action: "node_join", value });
      address = "";
      toast(status === "approved" ? T("Подключено к серверу", "Connected to the server") : T("Заявка отправлена: ждёт одобрения на сервере", "Request sent: waits for approval on the server"));
      void store.load();
    } catch (error) {
      toastFailure(error);
    } finally {
      joining = false;
    }
  }

  async function leave(): Promise<void> {
    try {
      await api.action({ action: "node_leave" });
      toast(T("Отключено от сервера", "Disconnected from the server"));
      void store.load();
    } catch (error) {
      toastFailure(error);
    }
  }
</script>

{#if !node || revoked || node.status === "not_joined"}
  <form autocomplete="off" onsubmit={join}>
    <input type="url" placeholder="https://aiflow.example.com" spellcheck="false" aria-label={T("Адрес сервера", "Server address")} bind:value={address} />
    <Button type="submit" variant="primary" disabled={joining}>{T("Подключить", "Connect")}</Button>
  </form>
  <span class="hint">{T("Подключает этот компьютер к серверу aiflow как ноду. Владелец сервера одобряет её у себя; перед одобрением сверьте отпечаток.",
    "Connects this computer to an aiflow server as a node. The server's owner approves it there; compare the fingerprint before approving.")}</span>
{/if}
{#if node}
  <div class={["node", failed && "failed"]}>
    <span class="dot"></span>
    <span class="text"><b>{node.origin}</b>{#if node.state}<span class="state"> · {node.state}</span>{/if}</span>
    <Button variant="danger" class="leave" onclick={() => (leaving = true)}>{T("Отключить", "Disconnect")}</Button>
  </div>
  {#if node.fingerprint}<span class="hint mono">{T("отпечаток ноды: ", "node fingerprint: ")}{node.fingerprint}</span>{/if}
  {#if chats !== undefined}
    <Checkbox bind:checked={() => chats, (on) => void settings.save("remote_chats", on)}>{T("Чаты через сервер", "Chats through the server")}</Checkbox>
    <span class="hint">{T("Панель на сервере показывает чаты сессий этого компьютера, и из неё можно писать агентам. Переписка проходит через сервер и на нём не хранится.",
      "The panel on the server shows the chats of the sessions of this computer, and you can write to the agents from it. The messages pass through the server and are not stored there.")}</span>
    {#if channel}<span class={["hint", { bad: channel.bad }]}>{channel.text}</span>{/if}
  {/if}
{/if}

{#if leaving}
  <Dialog title={T("Отключиться от сервера?", "Disconnect from the server?")} submit={T("Отключить", "Disconnect")} danger onclose={() => (leaving = false)} onsubmit={() => void leave()}>
    <p>{T("Ключ ноды будет удалён. Чтобы подключиться снова, нужно новое одобрение на сервере.", "The node key is removed. Connecting again needs a new approval on the server.")}</p>
  </Dialog>
{/if}

<style>
  form { display: flex; align-items: center; gap: 8px; }
  input { flex: 1; max-width: 420px; min-width: 0; height: 34px; padding: 0 10px; }
  .hint { font-size: 12.5px; color: var(--muted); }
  .bad { color: var(--w-fail); }
  .mono { font-family: var(--mono-text); }
  .node { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; }
  .dot { width: 9px; height: 9px; border-radius: 50%; background: var(--hook-ok); flex: none; }
  .text { font-size: 14px; }
  b { font-weight: 600; }
  .state { color: var(--muted); }
  .failed .dot { background: var(--hook-fail); }
  .failed .text, .failed .state { color: var(--w-fail); }
  .node :global(.leave) { margin-left: auto; }
</style>
