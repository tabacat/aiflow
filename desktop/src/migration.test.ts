import { test } from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, mkdirSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { hasOnlyPreMigrationArtifacts, needsDefaultHomeMigration, prepareUserData, readHomeLang, runMigrateHome } from "./migration";

function withTempDir(fn: (dir: string) => void): void {
  const dir = mkdtempSync(join(tmpdir(), "takt-migration-test-"));
  try {
    fn(dir);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

test("hasOnlyPreMigrationArtifacts accepts missing, empty, desktop-only, and toast-icon-only target homes", () => {
  withTempDir((dir) => {
    const target = join(dir, ".takt");
    assert.equal(hasOnlyPreMigrationArtifacts(target), true);

    mkdirSync(join(target, "desktop"), { recursive: true });
    writeFileSync(join(target, "takt-toast.ico"), "ico");
    assert.equal(hasOnlyPreMigrationArtifacts(target), true);

    writeFileSync(join(target, "config.json"), "{}");
    assert.equal(hasOnlyPreMigrationArtifacts(target), false);
  });
});

test("needsDefaultHomeMigration skips when --url or home override is present", () => {
  withTempDir((dir) => {
    const legacy = join(dir, ".aiflow");
    const target = join(dir, ".takt");
    mkdirSync(legacy, { recursive: true });

    assert.equal(needsDefaultHomeMigration({ hasUrl: false, hasHomeOverride: false, legacyHome: legacy, targetHome: target }), true);
    assert.equal(needsDefaultHomeMigration({ hasUrl: true, hasHomeOverride: false, legacyHome: legacy, targetHome: target }), false);
    assert.equal(needsDefaultHomeMigration({ hasUrl: false, hasHomeOverride: true, legacyHome: legacy, targetHome: target }), false);
  });
});

test("prepareUserData uses real userData on successful migration and temp userData on deferred migration", () => {
  withTempDir((dir) => {
    const legacy = join(dir, ".aiflow");
    const home = join(dir, ".takt");
    const tmpRoot = join(dir, "tmp");
    mkdirSync(legacy, { recursive: true });

    const deferred = prepareUserData({
      home,
      legacyHome: legacy,
      hasUrl: false,
      hasHomeOverride: false,
      exe: "takt.exe",
      tmpRoot,
      runMigrate: () => ({ ok: false, error: "locked by opencode" }),
    });
    assert.equal(deferred.usingTempUserData, true);
    assert.equal(deferred.userData, join(tmpRoot, "takt-desktop-migration"));
    assert.equal(deferred.migrationError, "locked by opencode");

    const moved = prepareUserData({
      home,
      legacyHome: legacy,
      hasUrl: false,
      hasHomeOverride: false,
      exe: "takt.exe",
      tmpRoot,
      runMigrate: () => ({ ok: true }),
    });
    assert.equal(moved.usingTempUserData, false);
    assert.equal(moved.userData, join(home, "desktop"));
    assert.equal(moved.migrationError, undefined);
  });
});

test("readHomeLang falls back to legacy config.json when target config.json does not exist", () => {
  withTempDir((dir) => {
    const legacy = join(dir, ".aiflow");
    const home = join(dir, ".takt");
    mkdirSync(legacy, { recursive: true });
    writeFileSync(join(legacy, "config.json"), JSON.stringify({ lang: "ru" }));

    assert.equal(readHomeLang(home, legacy, {}), "ru");
    assert.equal(readHomeLang(home, legacy, { TAKT_LANG: "en" }), "en");

    mkdirSync(home, { recursive: true });
    writeFileSync(join(home, "config.json"), JSON.stringify({ lang: "en" }));
    assert.equal(readHomeLang(home, legacy, {}), "en");
  });
});

test("runMigrateHome handles status 0 success, non-zero stderr propagation, and spawn/empty-output fallback", () => {
  const mkResult = (partial: { status: number | null; stderr?: string; stdout?: string; error?: Error }) => ({
    pid: 1,
    output: [null, partial.stdout ?? "", partial.stderr ?? ""],
    stdout: partial.stdout ?? "",
    stderr: partial.stderr ?? "",
    status: partial.status,
    signal: null,
    error: partial.error,
  });

  assert.deepEqual(
    runMigrateHome("takt.exe", { runSync: () => mkResult({ status: 0 }) }),
    { ok: true },
  );

  assert.deepEqual(
    runMigrateHome("takt.exe", { runSync: () => mkResult({ status: 1, stderr: "  Не удалось перенести данные\n" }) }),
    { ok: false, error: "Не удалось перенести данные" },
  );

  assert.deepEqual(
    runMigrateHome("takt.exe", { runSync: () => mkResult({ status: null, error: new Error("ENOENT") }) }),
    { ok: false, error: "ENOENT" },
  );

  assert.deepEqual(
    runMigrateHome("takt.exe", { runSync: () => mkResult({ status: 2 }) }),
    { ok: false, error: "migrate-home exited with code 2" },
  );
});
