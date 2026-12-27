// The look of the panel for the page of a plugin: aiflow.js makes the variables `--aiflow-<name>` of it. The names are a promise to the
// authors of plugins (docs/plugins.md), the variables of the panel behind them can change.
const COLORS = {
  bg: "--bg", surface: "--surface", "surface-2": "--surface-2", ink: "--ink", muted: "--muted", line: "--line", "line-strong": "--line-strong",
  link: "--link", ok: "--w-done", warn: "--w-wait", fail: "--w-fail", focus: "--link",
};
const FONTS = { font: "--font", mono: "--mono" };

/** The values of this moment. A colour is resolved: the page has none of the variables that it can be made of. */
export function readLook(place: HTMLElement): Record<string, string> {
  const probe = place.appendChild(document.createElement("i"));
  const style = getComputedStyle(probe);
  const values: Record<string, string> = {};
  for (const [name, variable] of Object.entries(COLORS)) {
    probe.style.color = `var(${variable})`;
    values[name] = style.color;
  }
  for (const [name, variable] of Object.entries(FONTS)) values[name] = style.getPropertyValue(variable).trim();
  probe.remove();
  return values;
}
