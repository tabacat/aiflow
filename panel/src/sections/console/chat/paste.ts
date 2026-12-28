// Long-text paste detection and `.txt` attachment creation for the chat composer.

export const LONG_PASTE_CHARS = 1500;
export const LONG_PASTE_LINES = 20;

/** Normalizes line breaks before checking whether pasted text should become a file attachment. */
export function isLongPaste(text: string): boolean {
  const normalized = text.replace(/\r\n?/g, "\n");
  return normalized.length >= LONG_PASTE_CHARS || normalized.split("\n").length >= LONG_PASTE_LINES;
}

/** Creates a `text/plain` file named `pasted.txt`, `pasted-2.txt`, … avoiding names already in `existing`. */
export function textFile(text: string, existing: readonly { name: string }[]): File {
  const taken = new Set(existing.map((file) => file.name.toLowerCase()));
  let name = "pasted.txt";
  for (let n = 2; taken.has(name.toLowerCase()); n++) name = `pasted-${n}.txt`;
  return new File([text], name, { type: "text/plain" });
}
