import { describe, expect, test } from "vitest";
import { indentJson } from "./result.ts";

describe("the indents of JSON", () => {
  test("the lines are those of JSON.stringify", () => {
    for (const value of [{ a: [1, { b: "x, {y}: [z]" }], c: [], d: {}, e: null }, [], "text", [true, "\"\\"]]) {
      expect(indentJson(JSON.stringify(value))).toBe(JSON.stringify(value, null, 2));
    }
  });

  test("a number that JavaScript cannot hold and an escaped letter stay as they are", () => {
    expect(indentJson('{"id":12345678901234567890,"sum":1.10,"name":"\\u0041"}')).toBe('{\n  "id": 12345678901234567890,\n  "sum": 1.10,\n  "name": "\\u0041"\n}');
  });
});
