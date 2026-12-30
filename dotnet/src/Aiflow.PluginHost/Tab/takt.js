// Takt gives this file to the page of a plugin: <script src="takt.js"></script> (legacy alias: aiflow.js) in the head.
// It tells the panel that the page is there and takes over the look of the panel: `lang` and `color-scheme` of the root
// element and the variables `--takt-*` (plus legacy `--aiflow-*`). After each change the window gets the events
// `takt:look` and `aiflow:look` with `detail: {scheme, language}`. `takt.openTask(project, task)` (and legacy
// `aiflow.openTask`) shows a task on the board of the panel.
(() => {
  const framed = parent !== window; // false: opened by itself, without the panel
  // The page does not know the port of the panel, and nothing that it says here is a secret.
  const tell = (message) => { if (framed) parent.postMessage(message, "*"); };
  const api = { openTask: (project, task) => tell({ type: "takt:open-task", project, task }) };
  window.takt = api;
  window.aiflow = api;
  if (!framed) return;
  const PANEL = /^http:\/\/127\.0\.0\.1(:\d+)?$/;
  addEventListener("message", ({ source, origin, data }) => {
    if (source !== parent || !PANEL.test(origin) || (data?.type !== "takt:look" && data?.type !== "aiflow:look")) return;
    const { scheme, language, values } = data;
    const root = document.documentElement;
    root.lang = language;
    root.style.colorScheme = scheme;
    for (const [name, value] of Object.entries(values)) {
      root.style.setProperty(`--takt-${name}`, value);
      root.style.setProperty(`--aiflow-${name}`, value);
    }
    dispatchEvent(new CustomEvent("takt:look", { detail: { scheme, language } }));
    dispatchEvent(new CustomEvent("aiflow:look", { detail: { scheme, language } }));
  });
  tell({ type: "takt:ready" });
})();
