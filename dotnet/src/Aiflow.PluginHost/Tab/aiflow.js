// aiflow gives this file to the page of a plugin: <script src="aiflow.js"></script> in the head. It tells the panel that the page is
// there and takes over the look of the panel: `lang` and `color-scheme` of the root element and the variables `--aiflow-*`. After each
// change the window gets the event `aiflow:look` with `detail: {scheme, language}`.
(() => {
  if (parent === window) return; // opened by itself, without the panel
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
  parent.postMessage({ type: "aiflow:ready" }, "*"); // the page does not know the port of the panel, and this is no secret
})();
