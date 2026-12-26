<script lang="ts">
  import { SvelteMap, SvelteSet } from "svelte/reactivity";
  import Button from "../../kit/Button.svelte";
  import { T } from "../../lib/lang.svelte.ts";
  import type { LimitHoldWindow } from "../../lib/types.ts";
  import { percent, resetTime, windowLabel } from "./limits.ts";
  import type { ShownHold } from "./subscriptions.ts";

  /** The subscriptions whose use reached the threshold of the user: their agents wait for the button. */
  interface Props {
    holds: ShownHold[];
    /** Allows the windows of the hold that the user sees here, not the ones that came since. → the error text, or null. */
    allow: (hold: ShownHold) => Promise<string | null>;
  }
  let { holds, allow }: Props = $props();
  const busy = new SvelteSet<string>();
  const failed = new SvelteMap<string, string>();
  const title = ({ name, computer }: ShownHold): string => (computer ? `${name} (${computer})` : name);

  function reached(window: LimitHoldWindow): string {
    const [used, threshold] = [percent(window.used_percent), percent(window.threshold_percent)];
    const head = `${windowLabel(window.id)}: ` + T(`${used} при пороге ${threshold}`, `${used}, threshold ${threshold}`);
    if (Date.parse(window.resets_at) <= Date.now()) return head + T(", окно уже сбросилось", ", the window has reset since");
    const at = resetTime(window.resets_at);
    return head + T(`, сброс ${at}`, `, resets ${at}`);
  }

  function waiting(count: number): string {
    if (!count) return T("Новые ходы агентов на этой подписке не начнутся.", "Agents on this subscription start no new turn.");
    return T(`Ждут задачи: ${count}. Задачи на других подписках идут.`, `Tasks waiting: ${count}. Tasks on other subscriptions go on.`);
  }

  function tip({ blocked }: ShownHold): string {
    if (blocked === "offline") return T("Компьютер офлайн: разрешить можно, когда он вернётся", "The computer is offline: allow the work when it is back");
    if (blocked === "no_project") return T("У этого компьютера нет проектов на сервере: разрешите в его локальной панели", "This computer has no projects on the server: allow the work in its local panel");
    return T("Эти пороги не сработают снова до сброса своих окон", "These thresholds do not stop the work again until their windows reset");
  }

  async function press(hold: ShownHold): Promise<void> {
    if (busy.has(hold.key)) return;
    busy.add(hold.key);
    failed.delete(hold.key);
    const text = await allow(hold);
    if (text) failed.set(hold.key, text);
    busy.delete(hold.key);
  }
</script>

{#each holds as hold (hold.key)}
  <section aria-label={T(`${title(hold)}: пауза по лимиту`, `${title(hold)}: paused at the limit`)}>
    <h3>{T(`${title(hold)} ждёт разрешения`, `${title(hold)} waits for your permission`)}</h3>
    {#each hold.windows as window (window.id)}<p>{reached(window)}</p>{/each}
    <p class="muted">{waiting(hold.waiting)}</p>
    {#if failed.has(hold.key)}<p class="error" role="alert">{failed.get(hold.key)}</p>{/if}
    <Button variant="primary" size="s" disabled={busy.has(hold.key) || !!hold.blocked} onclick={() => press(hold)} title={tip(hold)}>
      {busy.has(hold.key) ? T("Разрешаю…", "Allowing…") : T("Разрешить работу", "Allow the work")}
    </Button>
  </section>
{/each}

<style>
  section { display: flex; flex-direction: column; align-items: flex-start; gap: 4px; padding: 10px 12px 12px; border-top: 1px solid var(--rule); }
  h3 { font-size: 13px; font-weight: 650; color: var(--w-wait); margin: 0; }
  p { font-size: 12.5px; line-height: 1.4; color: var(--ink-2); margin: 0; overflow-wrap: anywhere; }
  .muted { color: var(--muted); }
  .error { color: var(--w-fail); }
  section :global(.btn) { margin-top: 5px; }
</style>
