import type { Panel } from "../../lib/panel.svelte.ts";
import { push } from "./push.svelte.ts";

export { default as SettingsPage } from "./SettingsPage.svelte";
export { default as SettingsWindows } from "./SettingsWindows.svelte";
export { appPlugins } from "./plugins/plugins.svelte.ts";
export type { Tool, ToolsAnswer } from "./types.ts";

/** On the server, when the page opens: the notifications of this browser go on with the current sign-in. */
export const startPush = (panel: Panel): Promise<void> => push(panel).start();
