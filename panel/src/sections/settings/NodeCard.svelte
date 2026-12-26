<script lang="ts">
  import { untrack } from "svelte";
  import Button from "../../kit/Button.svelte";
  import Dialog from "../../kit/Dialog.svelte";
  import { toast } from "../../kit/toast.svelte.ts";
  import { isSilent, toastFailure } from "../../lib/api.ts";
  import { T } from "../../lib/lang.svelte.ts";
  import { getPanel } from "../../lib/panel.svelte.ts";
  import JoinForm from "./JoinForm.svelte";

  /** The connection of this computer to an aiflow server. */
  const { api, store } = getPanel();
  const node = $derived(store.state?.node?.origin ? store.state.node : null);
  const revoked = $derived(node?.status === "revoked");
  /** Joined before the servers had codes. */
  const outdated = $derived(node?.status === "outdated");
  const failed = $derived(revoked || outdated || !!node?.error);

  let address = $state("");
  let code = $state("");
  /** Why the server did not connect this computer. */
  let refusal = $state("");
  let joining = $state(false);
  let leaving = $state(false);

  // The server stays the same: only its code is new.
  $effect(() => {
    if (outdated) untrack(() => (address ||= node?.origin ?? ""));
  });

  async function join(): Promise<void> {
    joining = true;
    refusal = "";
    try {
      await api.action({ action: "node_join", value: address.trim(), code: code.trim() });
      address = code = "";
      toast(T("Подключено к серверу", "Connected to the server"));
      void store.load();
    } catch (error) {
      if (!isSilent(error)) refusal = (error as Error).message;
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

{#if !node || revoked || outdated || node.status === "not_joined"}
  <JoinForm bind:address bind:code {joining} error={refusal} again={outdated} onjoin={() => void join()} />
{/if}
{#if node}
  <div class={["node", failed && "failed"]}>
    <span class="dot"></span>
    <span class="text"><b>{node.origin}</b>{#if node.state}<span class="state"> · {node.state}</span>{/if}</span>
    <Button variant="danger" class="leave" onclick={() => (leaving = true)}>{T("Отключить", "Disconnect")}</Button>
  </div>
  {#if node.fingerprint}<span class="hint mono">{T("отпечаток ноды: ", "node fingerprint: ")}{node.fingerprint}</span>{/if}
{/if}

{#if leaving}
  <Dialog title={T("Отключиться от сервера?", "Disconnect from the server?")} submit={T("Отключить", "Disconnect")} danger onclose={() => (leaving = false)} onsubmit={() => void leave()}>
    <p>{T("Ключ ноды будет удалён. Чтобы подключиться снова, нужен новый код с сервера.", "The node key is removed. Connecting again needs a new code from the server.")}</p>
  </Dialog>
{/if}

<style>
  .hint { font-size: 12.5px; color: var(--muted); }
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
