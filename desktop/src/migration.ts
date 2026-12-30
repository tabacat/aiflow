import { spawnSync, type SpawnSyncReturns } from "node:child_process";
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { homedir, tmpdir } from "node:os";
import { join } from "node:path";

export type MigrateHomeResult = { ok: true } | { ok: false; error: string };

export interface MigrationCheckOptions {
  hasUrl: boolean;
  hasHomeOverride: boolean;
  legacyHome: string;
  targetHome: string;
}

export interface PrepareUserDataOptions {
  home: string;
  legacyHome: string;
  hasUrl: boolean;
  hasHomeOverride: boolean;
  exe?: string;
  tmpRoot?: string;
  runMigrate?: (exe: string) => MigrateHomeResult;
}

export interface PreparedUserData {
  userData: string;
  usingTempUserData: boolean;
  migrationError?: string;
}

/** True when `targetHome` does not exist or contains only pre-migration shell/installer artifacts (`takt-toast.ico`, `desktop/`). */
export function hasOnlyPreMigrationArtifacts(targetHome: string): boolean {
  if (!existsSync(targetHome)) return true;
  try {
    const entries = readdirSync(targetHome, { withFileTypes: true });
    for (const entry of entries) {
      const lower = entry.name.toLowerCase();
      if (entry.isDirectory()) {
        if (lower !== "desktop") return false;
      } else if (lower !== "takt-toast.ico") {
        return false;
      }
    }
    return true;
  } catch {
    return false;
  }
}

/** True when desktop should attempt `~/.aiflow` -> `~/.takt` migration before initializing `userData` under `~/.takt/desktop`. */
export function needsDefaultHomeMigration(opts: MigrationCheckOptions): boolean {
  if (opts.hasUrl || opts.hasHomeOverride) return false;
  if (!existsSync(opts.legacyHome)) return false;
  return hasOnlyPreMigrationArtifacts(opts.targetHome);
}

/** Runs `takt.exe migrate-home` synchronously and returns whether migration succeeded or was deferred with an error. */
export function runMigrateHome(
  exe: string,
  opts?: {
    cwd?: string;
    timeoutMs?: number;
    runSync?: (file: string, args: readonly string[], options: { cwd: string; encoding: "utf8"; windowsHide: boolean; timeout: number }) => SpawnSyncReturns<string>;
  },
): MigrateHomeResult {
  const runner = opts?.runSync ?? ((file, args, options) => spawnSync(file, args, options));
  const result = runner(exe, ["migrate-home"], {
    cwd: opts?.cwd ?? homedir(),
    encoding: "utf8",
    windowsHide: true,
    timeout: opts?.timeoutMs ?? 65_000,
  });
  if (result.status === 0 && !result.error) {
    return { ok: true };
  }
  const detail = (result.stderr || result.stdout || result.error?.message || "").trim();
  return {
    ok: false,
    error: detail || `migrate-home exited with code ${result.status ?? "unknown"}`,
  };
}

/**
 * Resolves `userData` before `app.setPath("userData", ...)`.
 * Runs `takt migrate-home` first when default-home migration is needed; if deferred, falls back to a deterministic
 * temporary `userData` folder so Electron never creates `~/.takt/desktop` before migration completes.
 */
export function prepareUserData(opts: PrepareUserDataOptions): PreparedUserData {
  const realUserData = join(opts.home, "desktop");
  const needs = needsDefaultHomeMigration({
    hasUrl: opts.hasUrl,
    hasHomeOverride: opts.hasHomeOverride,
    legacyHome: opts.legacyHome,
    targetHome: opts.home,
  });
  if (!needs) {
    return { userData: realUserData, usingTempUserData: false };
  }

  const tempUserData = join(opts.tmpRoot ?? tmpdir(), "takt-desktop-migration");
  if (!opts.exe) {
    return { userData: tempUserData, usingTempUserData: true };
  }

  const outcome = (opts.runMigrate ?? ((bin) => runMigrateHome(bin)))(opts.exe);
  if (outcome.ok) {
    return { userData: realUserData, usingTempUserData: false };
  }
  return {
    userData: tempUserData,
    usingTempUserData: true,
    migrationError: outcome.error,
  };
}

/** Reads the UI language (`ru` | `en`), consulting env vars, `<home>/config.json`, and `<legacyHome>/config.json`. */
export function readHomeLang(home: string, legacyHome?: string, env: NodeJS.ProcessEnv = process.env): "ru" | "en" {
  const envLang = (env.TAKT_LANG ?? env.AIFLOW_LANG ?? "").trim().toLowerCase();
  if (envLang === "ru" || envLang === "en") return envLang;

  for (const dir of legacyHome ? [home, legacyHome] : [home]) {
    try {
      const cfg = JSON.parse(readFileSync(join(dir, "config.json"), "utf8")) as { lang?: unknown };
      if (cfg.lang === "ru") return "ru";
      if (cfg.lang === "en") return "en";
    } catch {
      // try next location
    }
  }
  return "en";
}
