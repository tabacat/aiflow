import { beforeEach, expect, test } from "vitest";
import { migrateStorage } from "./migrate.ts";

beforeEach(() => localStorage.clear());

test("copies legacy aiflow.* keys to takt.* without overwriting existing takt.* values", () => {
  localStorage.setItem("aiflow.lang", "ru");
  localStorage.setItem("aiflow.tab", "usage");
  localStorage.setItem("takt.tab", "stats");
  localStorage.setItem("other.key", "keep");

  migrateStorage(localStorage);

  expect(localStorage.getItem("takt.lang")).toBe("ru");
  expect(localStorage.getItem("takt.tab")).toBe("stats");
  expect(localStorage.getItem("aiflow.lang")).toBe("ru");
  expect(localStorage.getItem("other.key")).toBe("keep");
});

test("is a no-op when storage is missing or throws", () => {
  expect(() => migrateStorage(undefined)).not.toThrow();
  const broken = {
    get length(): number { throw new Error("denied"); },
  } as unknown as Storage;
  expect(() => migrateStorage(broken)).not.toThrow();
});
