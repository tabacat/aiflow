/** Merges `own` over `base`; on Windows replaces case-variant keys (e.g. `Path`/`PATH`), and empty values delete the key. */
export function mergeEnv(
  base: Record<string, string | undefined>,
  own: Record<string, string | undefined> | undefined,
  platform: NodeJS.Platform = process.platform,
): Record<string, string | undefined> {
  const env = { ...base };
  for (const [name, value] of Object.entries(own ?? {})) {
    if (value === undefined) {
      continue;
    }
    // Windows does not tell `Path` from `PATH`: the variable of the launch replaces the other spelling
    for (const known of Object.keys(env)) {
      if (known === name || (platform === "win32" && known.toLowerCase() === name.toLowerCase())) {
        delete env[known];
      }
    }
    if (value !== "") {
      env[name] = value;
    }
  }
  return env;
}
