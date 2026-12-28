// Markdown formatting toggles (bold, inline code, code block, quote) operating on `Draft`.
import type { Draft } from "./editing.ts";
import { boldRanges, hiddenBold, typedBlocks, type Range } from "./typed.ts";

export type FormatKind = "bold" | "code" | "codeBlock" | "quote";
export type ActiveFormats = Record<FormatKind, boolean>;

const BOLD_CORE = /^\*\*(?!\s)([^*\n]+)(?<!\s)\*\*$/;
const LINE_PARTS = /^(\s*)([\s\S]*?)(\s*)$/;
const FENCE = /^\s*```/;
const QUOTE = /^(\s*)(> )/;

interface Structure {
  bold: Range[];
  code: Range[];
  codeBlock: Range[];
}

function structureOf(source: string): Structure {
  const bold = boldRanges(source);
  const code: Range[] = [];
  const codeBlock: Range[] = [];
  let at = 0;
  for (const block of typedBlocks(source)) {
    const start = at;
    for (const part of block.parts) {
      const end = at + part.text.length;
      if (block.kind !== "code" && part.kind === "code") code.push([at, end]);
      at = end;
    }
    if (block.kind === "code") codeBlock.push([start, at]);
    at++; // line break between blocks
  }
  return { bold, code, codeBlock };
}

function lineBounds(text: string, start: number, end: number): [number, number] {
  const from = text.lastIndexOf("\n", start - 1) + 1;
  const effectiveEnd = start < end && text[end - 1] === "\n" ? end - 1 : end;
  const nl = text.indexOf("\n", effectiveEnd);
  const to = nl === -1 ? text.length : nl;
  return [from, to];
}

function enclosing(ranges: readonly Range[], start: number, end: number): Range | undefined {
  if (start === end) return ranges.find(([from, to]) => start > from && start < to);
  return ranges.find(([from, to]) => from <= start && end <= to);
}

function enclosingInclusive(ranges: readonly Range[], start: number, end: number): Range | undefined {
  return ranges.find(([from, to]) => from <= start && end <= to);
}

function trimmedSelection(text: string, start: number, end: number): [number, number] {
  let from = start;
  let to = end;
  while (from < to && /\s/.test(text[from]!)) from++;
  while (to > from && /\s/.test(text[to - 1]!)) to--;
  return [from, to];
}

function isBoldLines(slice: string): boolean {
  let anyBold = false;
  for (const line of slice.split("\n")) {
    const [, , core] = LINE_PARTS.exec(line)!;
    if (!core) continue;
    if (BOLD_CORE.test(core)) anyBold = true;
    else if (!core.includes("*")) return false;
  }
  return anyBold;
}

function makeDraft(text: string, start: number, end: number): Draft {
  return { text, start, end, back: false, hidden: hiddenBold(text, [start, end]) };
}

export function activeFormats(draft: Draft): ActiveFormats {
  const { text, start, end } = draft;
  const { bold, code, codeBlock } = structureOf(text);

  const inCodeBlock = enclosingInclusive(codeBlock, start, end) !== undefined;

  let inCode = enclosing(code, start, end) !== undefined;
  if (!inCode && start < end) {
    const [tStart, tEnd] = trimmedSelection(text, start, end);
    if (tStart < tEnd) inCode = code.some(([from, to]) => from === tStart && to === tEnd);
  }

  let inBold = enclosing(bold, start, end) !== undefined;
  if (!inBold && start < end && !inCodeBlock) {
    const [tStart, tEnd] = trimmedSelection(text, start, end);
    if (tStart < tEnd) {
      inBold = bold.some(([from, to]) => from === tStart && to === tEnd) || isBoldLines(text.slice(start, end));
    }
  }

  const [from, to] = lineBounds(text, start, end);
  const lines = text.slice(from, to).split("\n");
  const inQuote = lines.length > 0 && lines.every((line) => QUOTE.test(line));

  return { bold: inBold, code: inCode, codeBlock: inCodeBlock, quote: inQuote };
}

function toggleBold(draft: Draft): Draft {
  const { text, start, end } = draft;
  const { bold } = structureOf(text);

  const hit = enclosing(bold, start, end);
  if (hit) {
    const [from, to] = hit;
    const inner = text.slice(from + 2, to - 2);
    const next = text.slice(0, from) + inner + text.slice(to);
    const clamp = (pos: number) => Math.max(from, Math.min(from + inner.length, pos - 2));
    if (start === from && end === to) return makeDraft(next, from, from + inner.length);
    return makeDraft(next, clamp(start), clamp(end));
  }

  if (start === end) {
    const next = text.slice(0, start) + "****" + text.slice(end);
    return makeDraft(next, start + 2, start + 2);
  }

  const slice = text.slice(start, end);
  if (isBoldLines(slice)) {
    const unwrapped = slice
      .split("\n")
      .map((line) => {
        const [, lead, core, trail] = LINE_PARTS.exec(line)!;
        const match = BOLD_CORE.exec(core!);
        return match ? `${lead}${match[1]}${trail}` : line;
      })
      .join("\n");
    const next = text.slice(0, start) + unwrapped + text.slice(end);
    return makeDraft(next, start, start + unwrapped.length);
  }

  const wrapped = slice
    .split("\n")
    .map((line) => {
      const [, lead, core, trail] = LINE_PARTS.exec(line)!;
      if (!core || BOLD_CORE.test(core) || core.includes("*")) return line;
      return `${lead}**${core}**${trail}`;
    })
    .join("\n");
  const next = text.slice(0, start) + wrapped + text.slice(end);
  return makeDraft(next, start, start + wrapped.length);
}

function toggleCode(draft: Draft): Draft {
  const { text, start, end } = draft;
  const { code } = structureOf(text);

  let hit = enclosing(code, start, end);
  if (!hit && start < end) {
    const [tStart, tEnd] = trimmedSelection(text, start, end);
    if (tStart < tEnd) hit = code.find(([from, to]) => from === tStart && to === tEnd);
  }
  if (hit) {
    const [from, to] = hit;
    const inner = text.slice(from + 1, to - 1);
    const next = text.slice(0, from) + inner + text.slice(to);
    if (start <= from && end >= to) return makeDraft(next, start, end - 2);
    const clamp = (pos: number) => Math.max(from, Math.min(from + inner.length, pos - 1));
    return makeDraft(next, clamp(start), clamp(end));
  }

  if (start === end) {
    const next = text.slice(0, start) + "``" + text.slice(end);
    return makeDraft(next, start + 1, start + 1);
  }

  const slice = text.slice(start, end);
  if (slice.includes("\n")) return toggleCodeBlock(draft);

  const wrapped = `\`${slice}\``;
  const next = text.slice(0, start) + wrapped + text.slice(end);
  return makeDraft(next, start, start + wrapped.length);
}

function toggleCodeBlock(draft: Draft): Draft {
  const { text, start, end } = draft;
  const { codeBlock } = structureOf(text);

  const hit = enclosingInclusive(codeBlock, start, end);
  if (hit) {
    const [from, to] = hit;
    const lines = text.slice(from, to).split("\n");
    const openLen = lines[0]!.length + (lines.length > 1 ? 1 : 0);
    const hasClose = lines.length > 1 && FENCE.test(lines.at(-1)!);
    const innerLines = lines.slice(1, hasClose ? -1 : undefined);
    const inner = innerLines.join("\n");
    const next = text.slice(0, from) + inner + text.slice(to);
    if (start === from && end === to) return makeDraft(next, from, from + inner.length);
    const clamp = (pos: number) => Math.max(from, Math.min(from + inner.length, pos - openLen));
    return makeDraft(next, clamp(start), clamp(end));
  }

  const prefix = start > 0 && text[start - 1] !== "\n" ? "\n" : "";
  const suffix = end < text.length && text[end] !== "\n" ? "\n" : "";

  if (start === end) {
    const block = "```\n\n```";
    const next = text.slice(0, start) + prefix + block + suffix + text.slice(end);
    const caret = start + prefix.length + 4;
    return makeDraft(next, caret, caret);
  }

  const slice = text.slice(start, end);
  const trailingNewline = slice.endsWith("\n");
  const body = trailingNewline ? slice.slice(0, -1) : slice;
  const block = `\`\`\`\n${body}\n\`\`\``;
  const tail = trailingNewline ? "\n" : suffix;
  const next = text.slice(0, start) + prefix + block + tail + text.slice(end);
  const blockStart = start + prefix.length;
  return makeDraft(next, blockStart, blockStart + block.length);
}

function toggleQuote(draft: Draft): Draft {
  const { text, start, end } = draft;
  const [from, to] = lineBounds(text, start, end);
  const lines = text.slice(from, to).split("\n");
  const removing = lines.length > 0 && lines.every((line) => QUOTE.test(line));

  let offset = from;
  let startDelta = 0;
  let endDelta = 0;
  const updated = lines.map((line) => {
    const lineEnd = offset + line.length;
    let nextLine = line;
    let delta = 0;
    let markAt = offset;
    if (removing) {
      const match = QUOTE.exec(line)!;
      markAt = offset + match[1]!.length;
      nextLine = match[1]! + line.slice(match[0]!.length);
      delta = -2;
    } else if (!QUOTE.test(line)) {
      nextLine = `> ${line}`;
      delta = 2;
    }

    if (delta !== 0) {
      if (start === end) {
        if (start >= markAt) {
          startDelta += delta < 0 ? -Math.min(2, start - markAt) : delta;
        }
      } else {
        if (start > markAt) {
          startDelta += delta < 0 ? -Math.min(2, start - markAt) : delta;
        }
        if (end >= markAt && end > offset) {
          endDelta += delta < 0 ? -Math.min(2, end - markAt) : delta;
        } else if (end === offset && offset === from) {
          endDelta += Math.max(0, delta);
        }
      }
    }
    offset = lineEnd + 1;
    return nextLine;
  });

  const replacement = updated.join("\n");
  const next = text.slice(0, from) + replacement + text.slice(to);
  if (start === end) {
    const caret = Math.max(from, start + startDelta);
    return makeDraft(next, caret, caret);
  }
  const nextStart = Math.max(from, start + startDelta);
  const nextEnd = Math.max(nextStart, end + endDelta);
  return makeDraft(next, nextStart, nextEnd);
}

export function applyFormat(draft: Draft, kind: FormatKind): Draft {
  switch (kind) {
    case "bold": return toggleBold(draft);
    case "code": return toggleCode(draft);
    case "codeBlock": return toggleCodeBlock(draft);
    case "quote": return toggleQuote(draft);
  }
}
