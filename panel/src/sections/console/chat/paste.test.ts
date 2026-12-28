import { describe, expect, test } from "vitest";
import { isLongPaste, LONG_PASTE_CHARS, LONG_PASTE_LINES, textFile } from "./paste.ts";

describe("isLongPaste", () => {
  test("triggers at LONG_PASTE_CHARS and not one below", () => {
    expect(isLongPaste("a".repeat(LONG_PASTE_CHARS - 1))).toBe(false);
    expect(isLongPaste("a".repeat(LONG_PASTE_CHARS))).toBe(true);
  });

  test("triggers at LONG_PASTE_LINES and not one below", () => {
    expect(isLongPaste(Array(LONG_PASTE_LINES - 1).fill("x").join("\n"))).toBe(false);
    expect(isLongPaste(Array(LONG_PASTE_LINES).fill("x").join("\n"))).toBe(true);
  });

  test("normalizes CRLF and CR before counting chars and lines", () => {
    const crlfLines = Array(LONG_PASTE_LINES).fill("x").join("\r\n");
    expect(isLongPaste(crlfLines)).toBe(true);
    expect(isLongPaste(Array(LONG_PASTE_LINES - 1).fill("x").join("\r\n"))).toBe(false);
    // 1498 'a' + "\r\n" -> 1499 normalized chars, below 1500
    expect(isLongPaste(`${"a".repeat(LONG_PASTE_CHARS - 2)}\r\n`)).toBe(false);
    // 1499 'a' + "\r\n" -> 1500 normalized chars
    expect(isLongPaste(`${"a".repeat(LONG_PASTE_CHARS - 1)}\r\n`)).toBe(true);
  });
});

describe("textFile", () => {
  test("names the first file pasted.txt and deduplicates against existing files", async () => {
    const first = textFile("hello", []);
    expect(first.name).toBe("pasted.txt");
    expect(first.type).toBe("text/plain");
    expect(await first.text()).toBe("hello");

    const second = textFile("world", [first]);
    expect(second.name).toBe("pasted-2.txt");

    const third = textFile("again", [first, second]);
    expect(third.name).toBe("pasted-3.txt");

    // reuses pasted.txt when it is no longer attached
    const reused = textFile("fresh", [second]);
    expect(reused.name).toBe("pasted.txt");
  });
});
