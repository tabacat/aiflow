// aiflow gives this file to the page of a plugin: <script src="aiflow.js"></script> in the head. It tells the panel that the page is
// there and takes over the look of the panel: `lang` and `color-scheme` of the root element and the variables `--aiflow-*`. After each
// change the window gets the event `aiflow:look` with `detail: {scheme, language}`. `aiflow.openTask(project, task)` shows a task on
// the board of the panel.
(() => {
  const framed = parent !== window; // false: opened by itself, without the panel
  // The page does not know the port of the panel, and nothing that it says here is a secret.
  const tell = (message) => { if (framed) parent.postMessage(message, "*"); };
  window.aiflow = { openTask: (project, task) => tell({ type: "aiflow:open-task", project, task }) };
  if (!framed) return;
  const PANEL = /^http:\/\/127\.0\.0\.1(:\d+)?$/;
  addEventListener("message", ({ source, origin, data }) => {
    if (source !== parent || !PANEL.test(origin) || data?.type !== "aiflow:look") return;
    const { scheme, language, values } = data;
    const root = document.documentElement;
    root.lang = language;
    root.style.colorScheme = scheme;
    for (const [name, value] of Object.entries(values)) root.style.setProperty(`--aiflow-${name}`, value);
    dispatchEvent(new CustomEvent("aiflow:look", { detail: { scheme, language } }));
  });
  tell({ type: "aiflow:ready" });
})();
