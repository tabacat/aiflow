// "Allow the work" at a limit: the button of the list of projects and of the chat of a task.
import { isSilent } from "../../lib/api.ts";
import { T } from "../../lib/lang.svelte.ts";
import type { Panel } from "../../lib/panel.svelte.ts";
import type { ShownHold } from "./subscriptions.ts";

/** → why it did not work. The new state is loaded before the button is free again. */
export async function allowLimit({ api, store }: Panel, { provider, windows, project }: ShownHold): Promise<string | null> {
  try {
    const { limits } = await api.action({ action: "allow_limit", provider, windows: windows.map(({ id }) => id), ...(project && { project }) });
    const { state } = store;
    // The next snapshot of the computer comes later than its answer.
    if (state?.node_limits && limits) store.state = { ...state, node_limits: state.node_limits.map((told) => (told.project === project ? { ...told, limits } : told)) };
    else await store.load();
  } catch (error) {
    if (!isSilent(error)) return T("Не получилось: ", "Failed: ") + (error as Error).message;
  }
  return null;
}

export function holdTip({ blocked }: ShownHold): string {
  if (blocked === "offline") return T("Компьютер офлайн: разрешить можно, когда он вернётся", "The computer is offline: allow the work when it is back");
  if (blocked === "no_project") return T("У этого компьютера нет проектов на сервере: разрешите в его локальной панели", "This computer has no projects on the server: allow the work in its local panel");
  return T("Эти пороги не сработают снова до сброса своих окон", "These thresholds do not stop the work again until their windows reset");
}
