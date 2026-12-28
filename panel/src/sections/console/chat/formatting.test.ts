import { describe, expect, test } from "vitest";
import { draftOf, settled, type Draft } from "./editing.ts";
import { activeFormats, applyFormat } from "./formatting.ts";

/** Builds a focused Draft from a picture where `|` marks the caret or selection ends. */
function draft(picture: string): Draft {
  const [before, inside, after] = picture.split("|");
  const start = before!.length;
  const text = after === undefined ? before! + (inside ?? "") : before! + inside + after;
  return settled({ ...draftOf(text), start, end: after === undefined ? start : start + inside!.length }, true);
}

const picture = ({ text, start, end }: Draft) =>
  start === end
    ? `${text.slice(0, start)}|${text.slice(start)}`
    : `${text.slice(0, start)}|${text.slice(start, end)}|${text.slice(end)}`;

describe("bold formatting", () => {
  test("wraps and unwraps a selected word", () => {
    const wrapped = applyFormat(draft("a |word| b"), "bold");
    expect(picture(wrapped)).toBe("a |**word**| b");
    expect(activeFormats(wrapped).bold).toBe(true);

    const unwrapped = applyFormat(wrapped, "bold");
    expect(picture(unwrapped)).toBe("a |word| b");
    expect(activeFormats(unwrapped).bold).toBe(false);
  });

  test("unwraps when caret or sub-selection is inside bold", () => {
    const atCaret = draft("a **wo|rd** b");
    expect(activeFormats(atCaret).bold).toBe(true);
    expect(picture(applyFormat(atCaret, "bold"))).toBe("a wo|rd b");

    const inner = draft("a **|wo|rd** b");
    expect(activeFormats(inner).bold).toBe(true);
    expect(picture(applyFormat(inner, "bold"))).toBe("a |wo|rd b");
  });

  test("keeps outer whitespace outside asterisks", () => {
    const wrapped = applyFormat(draft("a| word |b"), "bold");
    expect(picture(wrapped)).toBe("a| **word** |b");
    expect(activeFormats(wrapped).bold).toBe(true);
    expect(picture(applyFormat(wrapped, "bold"))).toBe("a| word |b");
  });

  test("wraps each non-empty line in a multiline selection and skips lines with literal *", () => {
    const wrapped = applyFormat(draft("|first\n\n2 * 3\nsecond|"), "bold");
    expect(picture(wrapped)).toBe("|**first**\n\n2 * 3\n**second**|");
    expect(activeFormats(wrapped).bold).toBe(true);

    const unwrapped = applyFormat(wrapped, "bold");
    expect(picture(unwrapped)).toBe("|first\n\n2 * 3\nsecond|");
    expect(activeFormats(unwrapped).bold).toBe(false);

    const onlyStar = applyFormat(draft("|2 * 3|"), "bold");
    expect(picture(onlyStar)).toBe("|2 * 3|");
    expect(activeFormats(onlyStar).bold).toBe(false);
  });

  test("inserts empty bold markers at a collapsed caret", () => {
    expect(picture(applyFormat(draft("a | b"), "bold"))).toBe("a **|** b");
  });
});

describe("inline code formatting", () => {
  test("wraps, unwraps, and detects active inline code", () => {
    const wrapped = applyFormat(draft("run |npm test| now"), "code");
    expect(picture(wrapped)).toBe("run |`npm test`| now");
    expect(activeFormats(wrapped).code).toBe(true);

    const unwrapped = applyFormat(wrapped, "code");
    expect(picture(unwrapped)).toBe("run |npm test| now");
    expect(activeFormats(unwrapped).code).toBe(false);

    const atCaret = draft("run `np|m` now");
    expect(activeFormats(atCaret).code).toBe(true);
    expect(picture(applyFormat(atCaret, "code"))).toBe("run np|m now");
  });

  test("inserts backticks at a collapsed caret", () => {
    expect(picture(applyFormat(draft("a | b"), "code"))).toBe("a `|` b");
  });

  test("falls back to a fenced code block on a multiline selection", () => {
    const wrapped = applyFormat(draft("|line1\nline2|"), "code");
    expect(picture(wrapped)).toBe("|```\nline1\nline2\n```|");
    expect(activeFormats(wrapped).codeBlock).toBe(true);
  });
});

describe("code block formatting", () => {
  test("wraps selection with surrounding newlines and unwraps back", () => {
    const wrapped = applyFormat(draft("before |code| after"), "codeBlock");
    expect(picture(wrapped)).toBe("before \n|```\ncode\n```|\n after");
    expect(activeFormats(wrapped).codeBlock).toBe(true);

    const unwrapped = applyFormat(wrapped, "codeBlock");
    expect(picture(unwrapped)).toBe("before \n|code|\n after");
    expect(activeFormats(unwrapped).codeBlock).toBe(false);
  });

  test("inserts fenced block with caret inside at a collapsed caret", () => {
    expect(picture(applyFormat(draft("|"), "codeBlock"))).toBe("```\n|\n```");
    expect(picture(applyFormat(draft("hi|"), "codeBlock"))).toBe("hi\n```\n|\n```");
  });

  test("unwraps when caret is inside a fenced block", () => {
    const inside = draft("```\ncon|st x = 1;\n```");
    expect(activeFormats(inside).codeBlock).toBe(true);
    expect(picture(applyFormat(inside, "codeBlock"))).toBe("con|st x = 1;");
  });
});

describe("quote formatting", () => {
  test("toggles quote on the current line at a collapsed caret", () => {
    const quoted = applyFormat(draft("hel|lo"), "quote");
    expect(picture(quoted)).toBe("> hel|lo");
    expect(activeFormats(quoted).quote).toBe(true);

    const unquoted = applyFormat(quoted, "quote");
    expect(picture(unquoted)).toBe("hel|lo");
    expect(activeFormats(unquoted).quote).toBe(false);
  });

  test("toggles quote across multiple selected lines", () => {
    const quoted = applyFormat(draft("|first\nsecond|"), "quote");
    expect(picture(quoted)).toBe("|> first\n> second|");
    expect(activeFormats(quoted).quote).toBe(true);

    const unquoted = applyFormat(quoted, "quote");
    expect(picture(unquoted)).toBe("|first\nsecond|");
    expect(activeFormats(unquoted).quote).toBe(false);
  });

  test("adds quote only to unquoted lines in a mixed selection", () => {
    const quoted = applyFormat(draft("|> first\nsecond|"), "quote");
    expect(picture(quoted)).toBe("|> first\n> second|");
    expect(activeFormats(quoted).quote).toBe(true);
  });
});

describe("activeFormats", () => {
  test("reports combined quote and inline formats accurately", () => {
    expect(activeFormats(draft("> a **bo|ld** `x`"))).toEqual({
      bold: true,
      code: false,
      codeBlock: false,
      quote: true,
    });
    expect(activeFormats(draft("> a **bold** `|x|`"))).toEqual({
      bold: false,
      code: true,
      codeBlock: false,
      quote: true,
    });
    expect(activeFormats(draft("plain |text"))).toEqual({
      bold: false,
      code: false,
      codeBlock: false,
      quote: false,
    });
  });
});
