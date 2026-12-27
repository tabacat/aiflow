import { T } from "../../../lib/lang.svelte.ts";
import type { PluginPackage } from "./types.ts";

/** What a right of the manifest lets the plugin do. An unknown right comes from a newer aiflow: its name is all there is. */
export function rightText(right: string): string {
  switch (right) {
    case "secrets": return T("хранить свои ключи и пароли", "keep its own keys and passwords");
    case "projects": return T("видеть список проектов", "see the list of projects");
    case "tasks.read": return T("читать задачи всех проектов", "read the tasks of all projects");
    case "tasks.create": return T("ставить задачи в очередь", "queue tasks");
    case "events": return T("получать события очереди", "get the events of the queue");
    case "notifications": return T("показывать уведомления", "show notifications");
    case "tab": return T("иметь свою вкладку в панели", "have a tab of its own in the panel");
    default: return right;
  }
}

export function touchText(touch: PluginPackage["touches"][number]): string {
  switch (touch) {
    case "network": return T("сеть", "the network");
    case "files": return T("файлы", "files");
    case "processes": return T("запуск программ", "starting programs");
    case "native": return T("системные библиотеки", "system libraries");
  }
}
