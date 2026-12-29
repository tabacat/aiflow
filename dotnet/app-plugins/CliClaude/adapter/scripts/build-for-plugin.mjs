import { spawnSync } from "node:child_process";
import { existsSync, mkdirSync, readFileSync, rmSync, statSync, writeFileSync } from "node:fs";
import { join } from "node:path";

const root = process.cwd();
const inputsFile = process.argv[2];
const distDir = join(root, "dist");
const stampFile = join(distDir, ".inputs");
const lockDir = join(root, ".build-lock");
const pidFile = join(lockDir, "pid");

function isAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (e) {
    return e && e.code === "EPERM";
  }
}

function acquireLock() {
  const deadline = Date.now() + 120_000;
  while (Date.now() < deadline) {
    try {
      mkdirSync(lockDir);
      writeFileSync(pidFile, String(process.pid));
      return;
    } catch (e) {
      if (!e || e.code !== "EEXIST") throw e;
      try {
        if (existsSync(pidFile)) {
          const pid = Number(readFileSync(pidFile, "utf8").trim());
          if (!isAlive(pid)) {
            rmSync(lockDir, { recursive: true, force: true });
            continue;
          }
        } else if (Date.now() - statSync(lockDir).mtimeMs > 10_000) {
          rmSync(lockDir, { recursive: true, force: true });
          continue;
        }
      } catch {
        // race with owner releasing
      }
      Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 100);
    }
  }
  throw new Error("timed out waiting for CliClaude adapter build lock");
}

function releaseLock() {
  try {
    rmSync(lockDir, { recursive: true, force: true });
  } catch {
    // ignore
  }
}

function sortedLines(file) {
  if (!file || !existsSync(file)) return null;
  return readFileSync(file, "utf8")
    .split(/\r?\n/)
    .map((l) => l.trim())
    .filter(Boolean)
    .sort()
    .join("\n");
}

function isInstalled() {
  const lockPath = join(root, "package-lock.json");
  const installedPath = join(root, "node_modules", ".package-lock.json");
  if (!existsSync(lockPath) || !existsSync(installedPath)) return false;
  try {
    const want = JSON.parse(readFileSync(lockPath, "utf8")).packages ?? {};
    const have = JSON.parse(readFileSync(installedPath, "utf8")).packages ?? {};
    for (const [pkg, meta] of Object.entries(want)) {
      if (!pkg || meta.optional) continue;
      const cur = have[pkg];
      if (!cur || cur.version !== meta.version) return false;
    }
    return true;
  } catch {
    return false;
  }
}

function runNpm(args) {
  const res =
    process.platform === "win32"
      ? spawnSync("cmd.exe", ["/d", "/s", "/c", "npm", ...args], { cwd: root, stdio: "inherit" })
      : spawnSync("npm", args, { cwd: root, stdio: "inherit" });
  if (res.status !== 0) {
    process.exit(res.status ?? 1);
  }
}

acquireLock();
try {
  const want = sortedLines(inputsFile);
  const have = sortedLines(stampFile);
  if (want && have === want && existsSync(join(distDir, "claude-adapter.mjs"))) {
    process.exit(0);
  }
  rmSync(stampFile, { force: true });
  if (!isInstalled()) {
    const hasLock = existsSync(join(root, "package-lock.json"));
    runNpm(hasLock ? ["ci", "--omit=optional", "--no-audit", "--no-fund"] : ["install", "--omit=optional", "--no-audit", "--no-fund"]);
  }
  runNpm(["run", "build"]);
  mkdirSync(distDir, { recursive: true });
  if (want) {
    writeFileSync(stampFile, want + "\n");
  }
} finally {
  releaseLock();
}
