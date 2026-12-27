<script module lang="ts">
  /** What this browser allows: no Web Push at all, the user has forbidden it, not subscribed, subscribed. */
  export type PushState = "loading" | "unsupported" | "blocked" | "off" | "on";
  export type PushEvents = "question" | "plan" | "human" | "failure" | "finished" | "queue";
  export interface PushChoice {
    events: PushEvents[];
    /** null: every project, also a later one. */
    projects: string[] | null;
  }
</script>

<script lang="ts">
  import Button from "../../kit/Button.svelte";
  import Checkbox from "../../kit/Checkbox.svelte";
  import Spinner from "../../kit/Spinner.svelte";
  import { locale, T } from "../../lib/lang.svelte.ts";
  import type { CloseResult, PushLog } from "../../lib/push.ts";

  /** The notifications of this device. The owner does the work and changes the props. */
  interface Props {
    state: PushState;
    choice?: PushChoice;
    projects?: { key: string; name: string; computer: string }[];
    busy?: "on" | "off" | "test" | null;
    error?: string;
    /** The result of the last test. */
    note?: string;
    /** What the service worker has written down about the test notification. */
    log?: PushLog | null;
    onenable: () => void;
    ondisable: () => void;
    ontest: () => void;
    onchoose: (choice: PushChoice) => void;
  }
  let { state, choice = { events: [], projects: null }, projects = [], busy = null, error = "", note = "", log = null, onenable, ondisable, ontest, onchoose }: Props = $props();

  const EVENTS = $derived<{ id: PushEvents; label: string; text: string }[]>([
    { id: "question", label: T("Вопрос агента", "A question of an agent"), text: T("сессия ждёт вашего ответа", "a session waits for your answer") },
    { id: "plan", label: T("План на одобрение", "A plan to approve"), text: T("готов новый или изменённый план", "a new or changed plan is ready") },
    { id: "human", label: T("Нужен человек", "Needs you"), text: T("aiflow остановился и не решит сам", "aiflow has stopped and cannot decide by itself") },
    { id: "failure", label: T("Сбой", "A failure"), text: T("ошибка очереди или шага после мержа", "an error of the queue or of a step after the merge") },
    { id: "finished", label: T("Готово", "Finished"), text: T("задача смержена, выполнена, есть ответ", "a task is merged, done or answered") },
    { id: "queue", label: T("Очередь", "The queue"), text: T("пауза и продолжение, чужой комментарий в PR", "paused and resumed, an outside comment in a PR") },
  ]);

  const every = $derived(choice.projects === null);
  const toggled = <I,>(list: I[], item: I, on: boolean): I[] => (on ? [...list, item] : list.filter((other) => other !== item));

  // One line that the user can send as a screenshot: with the day and the seconds.
  const moment = (at: number): string => new Date(at).toLocaleString(locale(), { day: "2-digit", month: "2-digit", hour: "2-digit", minute: "2-digit", second: "2-digit" });
  const count = (value: number | undefined): string => (value === undefined ? "?" : String(value));

  function closeText({ at, tag, all, found, left, later, error: failed }: CloseResult): string {
    const parts = [T("снятие получено ", "the close came ") + moment(at)];
    if (found !== undefined) {
      parts.push(T("всего уведомлений: ", "notifications in all: ") + (all ? all.length + (all.length ? ` (${all.join(", ")})` : "") : "?"));
      parts.push(T(`с тегом ${tag}: ${found}`, `with the tag ${tag}: ${found}`));
      parts.push(T(`после закрытия: ${count(left)}, через секунду: ${count(later)}`, `after the close: ${count(left)}, a second later: ${count(later)}`));
    } else if (!failed) parts.push(T("итога нет", "no result"));
    if (failed) parts.push(T("ошибка: ", "error: ") + failed);
    return parts.join("; ");
  }
  function logText({ test, close, read }: PushLog): string {
    const shown = test === null ? T("показ проверки не записан", "no test on record") : T("проверка показана ", "the test was shown ") + moment(test);
    const closed = close && close.at >= (test ?? 0) ? closeText(close) : T(`снятие не получено (на ${moment(read)})`, `no close came (as of ${moment(read)})`);
    return `${shown}; ${closed}`;
  }
</script>

{#if state === "loading"}
  <span class="line muted" role="status"><Spinner /> {T("Загрузка…", "Loading…")}</span>
{:else if state === "unsupported"}
  <p>{T("Этот браузер не умеет принимать уведомления. Откройте панель в Chrome на Android.", "This browser cannot take notifications. Open the panel in Chrome on Android.")}</p>
{:else if state === "blocked"}
  <p>{T("Уведомления этого сайта запрещены в браузере. Разрешите их в настройках сайта (значок слева от адреса → «Разрешения» → «Уведомления») и обновите страницу.",
    "The browser blocks the notifications of this site. Allow them in the site settings (the icon to the left of the address → “Permissions” → “Notifications”) and reload the page.")}</p>
{:else if state === "off"}
  <p>{T("aiflow пришлёт уведомление на это устройство, когда понадобитесь вы. Панель может быть закрыта.", "aiflow sends a notification to this device when it needs you. The panel can be closed.")}</p>
  <div class="line">
    <Button variant="primary" disabled={busy !== null} onclick={onenable}>{busy === "on" ? T("Включаю…", "Turning on…") : T("Включить уведомления", "Turn on notifications")}</Button>
  </div>
{:else}
  <div class="line">
    <span class="on">{T("Включены на этом устройстве", "On for this device")}</span>
    <Button disabled={busy !== null} onclick={ontest}>{busy === "test" ? T("Отправляю…", "Sending…") : T("Проверить", "Send a test")}</Button>
    <Button disabled={busy !== null} onclick={ondisable}>{busy === "off" ? T("Отключаю…", "Turning off…") : T("Отключить", "Turn off")}</Button>
  </div>
  {#if note}<span class="muted" role="status">{note}</span>{/if}
  {#if log}<span class="muted log">{T("Диагностика: ", "Diagnostics: ")}{logText(log)}</span>{/if}

  <fieldset>
    <legend>{T("О чём уведомлять", "What to notify about")}</legend>
    {#each EVENTS as { id, label, text } (id)}
      <Checkbox checked={choice.events.includes(id)} onchange={(event) => onchoose({ ...choice, events: toggled(choice.events, id, event.currentTarget.checked) })}>
        <span class="event">{label}<span class="muted">{text}</span></span>
      </Checkbox>
    {/each}
  </fieldset>

  <fieldset>
    <legend>{T("Проекты", "Projects")}</legend>
    <Checkbox checked={every} onchange={(event) => onchoose({ ...choice, projects: event.currentTarget.checked ? null : projects.map(({ key }) => key) })}>
      <span class="event">{T("Все проекты", "All projects")}<span class="muted">{T("и те, что появятся позже", "and those that come later")}</span></span>
    </Checkbox>
    {#if choice.projects}
      {const chosen = $derived(choice.projects)}
      <div class="projects">
        {#each projects as { key, name, computer } (key)}
          <Checkbox checked={chosen.includes(key)} onchange={(event) => onchoose({ ...choice, projects: toggled(chosen, key, event.currentTarget.checked) })}>
            <span class="event">{name}<span class="muted">{computer}</span></span>
          </Checkbox>
        {:else}
          <span class="muted">{T("Проектов пока нет", "No projects yet")}</span>
        {/each}
      </div>
    {/if}
  </fieldset>
{/if}
{#if error}<span class="error" role="alert">{error}</span>{/if}

<style>
  p { margin: 0; font-size: 13.5px; line-height: 1.45; color: var(--ink-2); max-width: 620px; }
  .line { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; font-size: 13.5px; }
  .on { font-weight: 600; color: var(--st-ok); margin-right: 4px; }
  .muted { font-size: 12.5px; color: var(--muted); }
  .log { overflow-wrap: anywhere; }
  fieldset { border: 0; margin: 4px 0 0; padding: 0; min-width: 0; display: flex; flex-direction: column; gap: 10px; }
  legend { padding: 0; margin-bottom: 10px; font-size: 13.5px; font-weight: 600; }
  .event { display: flex; flex-wrap: wrap; align-items: baseline; gap: 0 8px; min-width: 0; }
  .projects { display: flex; flex-direction: column; gap: 10px; padding-left: 26px; }
  .error { font-size: 12.5px; color: var(--w-fail); }
</style>
