import { screen } from "@testing-library/svelte";
import { expect, test } from "vitest";
import { json, type Routes } from "../../fixtures/index.ts";
import { resizeTo } from "../../fixtures/phone.ts";
import { audit } from "../../fixtures/server.ts";
import { openSection, press, settle, testPage } from "../../fixtures/testing.ts";
import { AuditPage } from "./index.ts";

testPage();
const before = (url: string) => new URL(url, "http://panel").searchParams.get("before");
const open = (answer: Routes[string]) => openSection(AuditPage, { "GET /api/audit": answer }, { mode: "server", tab: "audit" });
const rows = () => screen.getAllByRole("row").length - 1;

test("the next page goes under the first; the last one has no button", async () => {
  const asked: string[] = [];
  await open(({ url }) => { asked.push(url); return audit(before(url)); });
  expect(rows()).toBe(8);
  expect(screen.getAllByText('{"project":"n1/webshop","task":"add-search"}')[0]).toBeTruthy();
  await press("More");
  expect(asked).toEqual(["/api/audit?limit=50", "/api/audit?limit=50&before=8"]);
  expect(rows()).toBe(11);
  expect(screen.queryByRole("button", { name: "More" })).toBeNull();
});

test("a page that fails keeps the rows, and the retry asks for the same page", async () => {
  let works = false;
  await open(({ url }) => (before(url) && !works ? json({ error: "locked" }, 500) : audit(before(url))));
  await press("More");
  expect(rows()).toBe(8);
  expect(screen.getByRole("alert").textContent).toContain("locked");
  works = true;
  await press("Retry");
  expect(rows()).toBe(11);
  expect(screen.queryByRole("alert")).toBeNull();
});

test("the tab opens on the first page again", async () => {
  const { ui } = await open(({ url }) => audit(before(url)));
  await press("More");
  ui.tab = "tasks";
  await settle();
  ui.tab = "audit";
  await settle();
  expect(rows()).toBe(8);
});

test("on a phone the list has every value, and a page that fails keeps it", async () => {
  resizeTo(360);
  let works = false;
  await open(({ url }) => (before(url) && !works ? json({ error: "locked" }, 500) : audit(before(url))));
  const text = () => document.querySelector("section")!.textContent!;
  const entries = [...audit(null).rows, ...audit("8").rows];
  await press("More");
  expect(screen.getByRole("alert").textContent).toContain("locked");
  for (const { actor, ip, action } of entries.slice(0, 8)) for (const value of [actor, ip, action]) expect(text()).toContain(value ?? "");
  works = true;
  await press("Retry");
  expect(screen.getAllByRole("listitem")).toHaveLength(11);
  expect(text()).toContain('{"project":"n1/webshop","task":"add-search"}');
  expect(screen.queryByRole("button", { name: "More" })).toBeNull();
});

test("nothing yet", async () => {
  await open(() => ({ rows: [] }));
  expect(screen.getByText("No entries")).toBeTruthy();
});
