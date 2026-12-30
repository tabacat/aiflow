/**
 * Copies legacy `aiflow.*` localStorage keys to `takt.*` once, without overwriting any existing `takt.*` value.
 */
export function migrateStorage(storage: Storage | undefined = globalThis.localStorage): void {
  if (!storage) return;
  try {
    const legacy: string[] = [];
    for (let i = 0; i < storage.length; i++) {
      const key = storage.key(i);
      if (key?.startsWith("aiflow.")) legacy.push(key);
    }
    for (const key of legacy) {
      const next = `takt.${key.slice("aiflow.".length)}`;
      if (storage.getItem(next) === null) {
        const value = storage.getItem(key);
        if (value !== null) storage.setItem(next, value);
      }
    }
  } catch {
    // storage may be unavailable (private mode / sandbox)
  }
}
