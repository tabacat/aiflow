import { mount } from "svelte";
import Frame from "./frame/Frame.svelte";
import { setLang, toLang } from "./lib/lang.svelte.ts";
import { migrateStorage } from "./lib/migrate.ts";
import { Panel } from "./lib/panel.svelte.ts";
import "./styles/index.css";

migrateStorage();

/** What the backend put into the page: see index.html. */
const meta = (name: string): string => document.querySelector<HTMLMetaElement>(`meta[name="aiflow-${name}"]`)?.content ?? "";

const mode = meta("mode") === "server" ? "server" : "local";
setLang(toLang(meta("lang")));
const preview = location.pathname === "/preview" ? location.search : null;
mount(Frame, {
  target: document.getElementById("app")!,
  props: { panel: new Panel({ mode, token: meta("token"), terminal: meta("terminal"), preview, desktop: window.taktDesktop ?? window.aiflowDesktop, hash: location.hash }) },
});

// The worker shows the page "the service is not running". The server has another one, only for notifications (lib/push.ts), and in development it would serve old files.
if (import.meta.env.PROD && mode === "local") navigator.serviceWorker?.register("/sw.js").catch(() => undefined);
