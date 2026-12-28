import { expect, test } from "bun:test";
import { mergeEnv } from "../src/env";
import { startLines } from "../src/stdio";

test("mergeEnv replaces Windows Path with PATH case-insensitively without duplicates", () => {
  const merged = mergeEnv({ Path: "C:\\Windows", KEEP: "1" }, { PATH: "C:\\job\\bin;C:\\Windows" }, "win32");
  expect(merged.PATH).toBe("C:\\job\\bin;C:\\Windows");
  expect("Path" in merged).toBe(false);
  expect(merged.KEEP).toBe("1");
});

test("mergeEnv deletes keys with empty string values", () => {
  const win = mergeEnv({ GH_TOKEN: "bot", Path: "C:\\Windows", OTHER: "x" }, { gh_token: "", OTHER: "y" }, "win32");
  expect("GH_TOKEN" in win).toBe(false);
  expect("gh_token" in win).toBe(false);
  expect(win.OTHER).toBe("y");

  const unix = mergeEnv({ GH_TOKEN: "bot", gh_token: "lower" }, { GH_TOKEN: "" }, "linux");
  expect("GH_TOKEN" in unix).toBe(false);
  expect(unix.gh_token).toBe("lower");
});

test("startLines uses mergeEnv to unset empty-string env overrides", async () => {
  const prev = process.env.AIFLOW_TEST_UNSET;
  process.env.AIFLOW_TEST_UNSET = "present";
  try {
    const out: string[] = [];
    const srv = startLines(
      [process.execPath, "-e", 'console.log(JSON.stringify({ unset: process.env.AIFLOW_TEST_UNSET ?? null, set: process.env.AIFLOW_TEST_SET ?? null }))'],
      process.cwd(),
      { AIFLOW_TEST_UNSET: "", AIFLOW_TEST_SET: "ok" },
    );
    srv.wire.onLine((line) => out.push(line));
    await srv.exited;
    expect(JSON.parse(out[0])).toEqual({ unset: null, set: "ok" });
  } finally {
    if (prev === undefined) {
      delete process.env.AIFLOW_TEST_UNSET;
    } else {
      process.env.AIFLOW_TEST_UNSET = prev;
    }
  }
});
