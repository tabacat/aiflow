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
    case "agents.tools": return T("давать инструменты агентам плагинов", "give tools to plugin agents");
    case "agents": return T("запускать своих агентов", "run its own agents");
    case "agents.shared": return T("запускать агентов других плагинов, которые это разрешили, в том числе тех, что могут писать и запускать программы", "start agents of other plugins that allow it, also those that can write and run programs");
    case "cli": return T("интеграция с агентским CLI (сессии, ревью, хуки, харнесс, лимиты)", "agent CLI integration (sessions, reviews, hooks, harness, limits)");
    case "plans.approve": return T("одобрять планы задач", "approve the plans of tasks");
    case "paths.allow": return T("открывать задачам защищённые пути", "open protected paths to tasks");
    case "merge": return T("доводить до мержа PR, остановленные на ревью или мерже", "bring pull requests that stopped at the review or the merge to the merge");
    case "settings.security": return T("менять правила одобрения, мержа и защищённых путей", "change the rules of approval, merge and protected paths");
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
